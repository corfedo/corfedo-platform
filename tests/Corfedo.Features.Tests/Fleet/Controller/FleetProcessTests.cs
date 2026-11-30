using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Corfedo.Engine.Protocol.V1;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Engine;

namespace Corfedo.Features.Tests.Fleet.Controller;

[Trait("Category", "Integration")]
public sealed class FleetProcessTests
{
    // Two separate Control processes share real PostgreSQL. Pause or cut only the first process's product database connection;
    // its live HTTPS watch must not deliver cached authority, and after natural expiry a greater-epoch owner alone may place work.
    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task Paused_or_partitioned_process_cannot_resume_authority_after_takeover(bool partition)
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync(); await f.AcceptAsync();
        var root = Path.Combine(f.Control.Artifacts.Root, "fleet-processes");
        var oldRoot = Path.Combine(root, "old"); var nextRoot = Path.Combine(root, "next");
        await using var network = new PostgresTcpFault(await f.Forge.Identity.Database.CreateRuntimeConnectionAsync());
        var stale = StartAsync(f, oldRoot, partition ? "partition" : "pause", connection: network.ConnectionString);
        try
        {
            var endpoint = await EndpointAsync(oldRoot);
            await Eventual.UntilAsync(() => Task.FromResult(File.Exists(Path.Combine(oldRoot, "claim.json"))), "first process claim", TimeSpan.FromSeconds(20));
            using var certificate = X509Certificate2.CreateFromPem(endpoint.Certificate);
            var identities = new Corfedo.Testing.Hosting.Fleet.EngineNodeIdentities(certificate);
            identities.Use(node.Node.NodeId, NodeRole.Search, X509Certificate2.CreateFromPem(endpoint.NodeCertificate, endpoint.NodeKey));
            using var channel = GrpcChannel.ForAddress(endpoint.Address, new() { HttpHandler = identities, DisposeHttpClient = true });
            using var watch = new EngineFleet.EngineFleetClient(channel).WatchAssignments(new() { Node = node.Node }, f.Headers(node.Node.NodeId), deadline: DateTime.UtcNow.AddSeconds(20), cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(await f.SnapshotAsync(node), await watch.ResponseStream.ReadSetAsync(TestContext.Current.CancellationToken));
            if (partition)
            {
                network.Cut(); await File.WriteAllTextAsync(Path.Combine(oldRoot, "cut"), "cut", TestContext.Current.CancellationToken);
                var failure = await Assert.ThrowsAsync<RpcException>(() => watch.ResponseStream.MoveNext(TestContext.Current.CancellationToken));
                Assert.True(failure.StatusCode == StatusCode.Unavailable,
                    $"Expected Unavailable, got {failure.StatusCode}: {await File.ReadAllTextAsync(Path.Combine(oldRoot, "transport-failure.txt"), TestContext.Current.CancellationToken)}");
                await Eventual.UntilAsync(() => Task.FromResult(File.Exists(Path.Combine(oldRoot, "refused"))), "disconnected Control refuses mutations", TimeSpan.FromSeconds(15));
            }
            await using var db = f.Forge.Identity.TenantDb();
            await Eventual.UntilAsync(() => f.LeaseEndedAsync(), "natural five-second fixture lease expiry", TimeSpan.FromSeconds(10));
            var successor = await StartAsync(f, nextRoot, "recover");
            Assert.True(successor.ExitCode == 0, successor.Output);
            var oldEpoch = Epoch(await File.ReadAllTextAsync(Path.Combine(oldRoot, "claim.json"), TestContext.Current.CancellationToken));
            var newEpoch = Epoch(await File.ReadAllTextAsync(Path.Combine(nextRoot, "claim.json"), TestContext.Current.CancellationToken));
            Assert.Equal(oldEpoch + 1, newEpoch);
            var beforeResume = await f.SnapshotAsync(node);
            Assert.Equal(2, beforeResume.Search.Count);
            // An open stream keeps the paused process's Kestrel shutdown waiting until the stream deadline.
            watch.Dispose();
            network.Restore(); await File.WriteAllTextAsync(Path.Combine(oldRoot, "resume"), "resume", TestContext.Current.CancellationToken);
            var old = await stale; Assert.True(old.ExitCode == 0, old.Output);
            Assert.Equal(beforeResume, await f.SnapshotAsync(node));
            Assert.Null((await db.RepositoryPublications.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).ServingBuildId);
        }
        finally
        {
            network.Restore(); Directory.CreateDirectory(oldRoot);
            await File.WriteAllTextAsync(Path.Combine(oldRoot, "cut"), "finish bounded child", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(oldRoot, "resume"), "finish bounded child", TestContext.Current.CancellationToken);
            await stale;
        }
    }

    // SIGKILL a hosted Control after SQL save but before placement/publication commit while a second hosted Control is running.
    // The survivor must recover durable demand, publish once from exact reports through another host, and preserve full-snapshot authority.
    [Theory]
    [InlineData("place")][InlineData("publish")]
    public async Task Hosted_survivor_recovers_an_abrupt_kill_without_partial_authority(string boundary)
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        var root = Path.Combine(f.Control.Artifacts.Root, "fleet-kill");
        var crashRoot = Path.Combine(root, "crash"); var survivorRoot = Path.Combine(root, "survivor");
        var crash = StartAsync(f, crashRoot, "crash", boundary);
        Task<TestProcessResult>? survivor = null;
        ulong sequence = 0;
        async Task ReportAsync()
        {
            // The deliberate pre-commit fault holds the node lock. Bound fixture RPCs so they cannot hide the saved marker.
            Assert.Equal(LifecycleDecision.Accepted, (await f.Control.Client.HeartbeatAsync(new() { Node = node.Node, Sequence = ++sequence },
                f.Headers(node.Node.NodeId), deadline: DateTime.UtcNow.AddSeconds(1))).Decision);
            using (var bound = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
                Assert.True((await f.Client.ReportReadinessAsync(ServingFixture.Ready(await f.SnapshotAsync(node)), f.Headers(node.Node.NodeId),
                    bound.Token)).IncarnationAccepted);
        }
        try
        {
            await EndpointAsync(crashRoot);
            try
            {
                await Eventual.UntilAsync(async () =>
                {
                    if (File.Exists(Path.Combine(crashRoot, "saved"))) return true;
                    if (boundary == "publish") await ReportAsync();
                    return false;
                }, "Control reaches uncommitted placement/publication SQL", TimeSpan.FromSeconds(20));
            }
            catch (TimeoutException)
            {
                await using var state = f.Forge.Identity.TenantDb();
                var progress = await state.RepositoryReconciliations.Select(w => new { w.Outcome, w.LastError, w.WaitingReason })
                    .SingleOrDefaultAsync(cancellationToken: TestContext.Current.CancellationToken);
                var record = progress is null ? null : await f.RepositoryRecordAsync(f.RepositoryId);
                var work = new { progress, record?.RequestedRevision, record?.ConvergedRevision, record?.Lease.Epoch };
                var saved = File.Exists(Path.Combine(crashRoot, "saved"));
                throw new TimeoutException($"Control did not reach {boundary}: {JsonSerializer.Serialize(new { saved, work })}");
            }
            await using var db = f.Forge.Identity.TenantDb();
            if (boundary == "publish")
                Assert.Null((await db.RepositoryPublications.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).ServingBuildId);
            else Assert.Empty(await db.DesiredPlacements.Where(p => p.Kind == Corfedo.Data.Entities.Indexing.IndexArtifactKind.Shard).ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
            survivor = StartAsync(f, survivorRoot, "host");
            await EndpointAsync(survivorRoot);
            await File.WriteAllTextAsync(Path.Combine(crashRoot, "kill"), "kill this owned process", TestContext.Current.CancellationToken);
            var killed = await crash;
            Assert.Equal(137, killed.ExitCode);
            await Eventual.UntilAsync(async () =>
            {
                await ReportAsync();
                return await db.RepositoryPublications.AnyAsync(p => p.ServingBuildId == build.TargetBuildId);
            }, "survivor autonomously publishes exact code", TimeSpan.FromSeconds(25));
            Assert.Single(await db.AuditEvents.Where(a => a.Action == "serving.build.published").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.All((await f.SnapshotAsync(node)).Search, p => Assert.Equal(EngineGuid.ToBytes(build.TargetBuildId), p.Artifact.Content.Build.BuildId));
        }
        finally
        {
            Directory.CreateDirectory(crashRoot); Directory.CreateDirectory(survivorRoot);
            await File.WriteAllTextAsync(Path.Combine(crashRoot, "kill"), "finish owned process", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(crashRoot, "stop"), "stop", TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(Path.Combine(survivorRoot, "stop"), "stop", TestContext.Current.CancellationToken);
            await crash;
            if (survivor is not null) { var result = await survivor; Assert.True(result.ExitCode == 0, result.Output); }
        }
    }

    private static long Epoch(string json) { using var document = JsonDocument.Parse(json); return document.RootElement.GetProperty("Epoch").GetInt64(); }

    private static async Task<FleetProcessEndpoint> EndpointAsync(string root)
    {
        FleetProcessEndpoint? endpoint = null;
        await Eventual.UntilAsync(async () =>
        {
            var path = Path.Combine(root, "endpoint.json");
            if (!File.Exists(path)) return false;
            endpoint = JsonSerializer.Deserialize<FleetProcessEndpoint>(await File.ReadAllTextAsync(path));
            return endpoint is not null;
        }, "child Control HTTPS startup", TimeSpan.FromSeconds(25));
        return endpoint!;
    }

    private static async Task<TestProcessResult> StartAsync(ServingFixture f, string root, string mode, string boundary = "place", string? connection = null)
    {
        Directory.CreateDirectory(root);
        return await TestProcess.RunAsync("dotnet", [typeof(FleetProcessTests).Assembly.Location, "probe-fleet-process"],
            new Dictionary<string, string> { ["CORFEDO_CRASH_TEST_POSTGRES"] = connection ?? await f.Forge.Identity.Database.CreateRuntimeConnectionAsync() },
            JsonSerializer.Serialize(new FleetProcessInput { Mode = mode, Root = root, Boundary = boundary,
                Storage = f.Control.Artifacts.Settings, Forge = f.Forge.ProcessConfiguration,
                AuthenticationConnection = await f.Forge.Identity.Database.CreateAuthenticationConnectionAsync() }), TimeSpan.FromSeconds(100));
    }
}
