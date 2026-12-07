using Corfedo.Features.Fleet.Nodes;
using Corfedo.Features.Fleet.Serving;
using Corfedo.Troupe.Testing;
using Corfedo.Data.Entities.Catalog;
using System.Text.Json;
using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Repositories;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Reads;
using Corfedo.Host.Commands;
using Corfedo.Features.Sources.Forge;
using Corfedo.Runtime.Execution;
using Corfedo.Testing.Containers;
using Corfedo.Testing.Processes;
using Corfedo.Testing.Transport;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Corfedo.Features.Engine;

namespace Corfedo.Testing.Hosting.EndToEnd;

public sealed record EngineFleetChecks
{
    public Func<Guid, Task>? FirstPublication { get; init; }
    public Func<Guid, Task>? Replacement { get; init; }
    public Func<Guid, string, Task>? SurvivingReplica { get; init; }
    public Func<Guid, string, Task>? MissingBuilds { get; init; }
    public Func<long[], Task>? MultiRepository { get; init; }
    public Func<string, Task>? Deletion { get; init; }
}

public sealed class EngineFleetFixture : IAsyncDisposable
{
    private readonly TestCertificates _certificates = new();
    public ContainerWorkspace Containers { get; }
    public string Workspace => Containers.Workspace;
    public ForgeTestFixture Forge { get; private set; } = null!;
    public EngineIndexerFixture Engine { get; private set; } = null!;
    public EngineSearchNodes Nodes { get; private set; } = null!;
    public RequestIndexBuildRequest Request { get; private set; } = null!;
    public Guid FirstBuild { get; private set; }
    private EngineGitServer? _git;
    private readonly Dictionary<long, long> _configurations = [];
    /// <summary>The IDs of the test Git server's repositories, by name.</summary>
    public IReadOnlyDictionary<string, long> Repositories { get; private set; } = new Dictionary<string, long>();
    private EngineFleetFixture(EngineTestInputs inputs) { Containers = new(inputs.WorkspaceRoot); }

    /// <summary>
    /// The fleet over repositories made from <paramref name="repositories"/> (name, then path and content) and served by a test Git
    /// server, discovered on the server's origin and configured to build <c>main</c>. Control and the indexer run; the search nodes are not
    /// started and nothing is built (<see cref="BuildAsync"/>).
    /// </summary>
    public static async Task<EngineFleetFixture> CreateAsync(EngineTestInputs inputs, Action<IServiceCollection, HostedOwners> register,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> repositories)
    {
        var fixture = new EngineFleetFixture(inputs);
        try
        {
            var git = fixture._git = await EngineGitServer.StartAsync(inputs.ContainerHost, Path.Combine(fixture.Workspace, "git"), repositories);
            var forge = fixture.Forge = await ForgeTestFixture.CreateAsync(register, origin: git.Origin);
            var metadata = repositories.Keys.Select((name, index) => new GitHubRepository { ExternalRepositoryId = 1000 + index,
                GlobalId = "R_" + (1000 + index).ToString(System.Globalization.CultureInfo.InvariantCulture), FullName = name,
                CloneUrl = git.Origin + "/" + name + ".git", Archived = false, Disabled = false, Fork = false,
                Visibility = RepositoryVisibility.Public }).ToArray();
            foreach (var item in metadata) forge.BuildRepositories[item.ExternalRepositoryId.ToString(System.Globalization.CultureInfo.InvariantCulture)] = item;
            forge.Pages[1] = new() { Repositories = metadata, HasMore = false };
            await forge.DiscoverAsync(await forge.CreateRuleAsync());
            await forge.WaitForFeedAsync();
            var listed = (await forge.Gateway(false).InvokeAsync(new ListRepositoriesRequest(), forge.Identity.Authority)).Repositories;
            fixture.Repositories = metadata.ToDictionary(x => x.FullName,
                x => Assert.Single(listed, r => r.Name == Corfedo.Contracts.Search.CodeRepositoryName.Canonical(git.Origin, x.FullName)).RepositoryId);
            foreach (var id in fixture.Repositories.Values)
                fixture._configurations[id] = (await forge.Gateway(false).InvokeAsync(new UpdateIndexConfigurationRequest { RepositoryId = id,
                    ExpectedRevision = 1, RefSelector = "refs/heads/main", Settings = new() }, forge.Identity.Authority)).Configuration.Revision;
            fixture.Engine = await EngineIndexerFixture.CreateAsync(inputs, forge, fleet: true, containers: fixture.Containers,
                configure: builder => builder.TestServices(ProfileHost.Owner, services => services.AddSingleton(new EngineFleetReadinessTrace(fixture.Workspace))
                    .Configure<Grpc.AspNetCore.Server.GrpcServiceOptions>(options => options.Interceptors.Add<EngineFleetReadinessTrace>())));
            await fixture.Engine.StartWorkerAsync(git.Authority);
            fixture.Nodes = new(inputs, fixture.Containers, fixture.Engine.Control, fixture._certificates);
            return fixture;
        }
        catch { await fixture.DisposeAsync(); throw; }
    }

    /// <summary>Builds the test Git server's repository <paramref name="name"/> at its commit; returns the build once it is accepted.</summary>
    public async Task<Guid> BuildAsync(string name)
    {
        var id = Repositories[name];
        // The forge answers every revision request with this commit, which the build pins when it is requested.
        Forge.Commit = _git!.Commits[name];
        var build = (await Forge.Gateway(false).InvokeAsync(new RequestIndexBuildRequest { RepositoryId = id,
            ExpectedConfigurationRevision = _configurations[id], IdempotencyKey = Guid.NewGuid() }, Forge.Identity.Authority)).Build;
        Assert.Equal(_git.Commits[name], build.PinnedCommit);
        await Eventual.UntilAsync(async () =>
        {
            await using var db = Forge.Identity.TenantDb();
            var state = await db.IndexBuilds.Where(x => x.BuildId == build.BuildId).Select(x => x.State).SingleAsync();
            Assert.NotEqual(IndexBuildState.Failed, state);
            return state == IndexBuildState.Accepted;
        }, $"accepted build of {name} from the test Git server", TimeSpan.FromMinutes(2));
        return build.BuildId;
    }

    public static async Task<EngineFleetFixture> CreateAsync(EngineTestInputs inputs, Action<IServiceCollection, HostedOwners> register)
    {
        var fixture = new EngineFleetFixture(inputs);
        try
        {
            fixture.Forge = await ForgeTestFixture.CreateAsync(register, origin: "https://github.com");
            var forge = fixture.Forge;
            forge.Commit = EngineIndexerFixture.RepositoryCommit;
            forge.BuildRepository = new GitHubRepository { ExternalRepositoryId = 7528679, GlobalId = "R_7528679", FullName = "octokit/octokit.net",
                CloneUrl = "https://github.com/octokit/octokit.net.git", Archived = false, Disabled = false,
                Fork = false, Visibility = RepositoryVisibility.Public };
            forge.Pages[1] = new() { Repositories = [forge.BuildRepository], HasMore = false };
            var request = await forge.CreateBuildRequestAsync();
            var configuration = (await forge.Gateway(false).InvokeAsync(new UpdateIndexConfigurationRequest { RepositoryId = request.RepositoryId,
                ExpectedRevision = 1, RefSelector = "refs/heads/main", Settings = new() { MaxFileBytes = 512 * 1024, MaxPartitionBytes = 8 * 1024 * 1024,
                    ExcludeOverrides = ["**/bin/**", "**/obj/**"] } }, forge.Identity.Authority)).Configuration;
            fixture.Request = request with { ExpectedConfigurationRevision = configuration.Revision };
            var build = (await forge.Gateway(false).InvokeAsync(fixture.Request, forge.Identity.Authority)).Build;
            fixture.FirstBuild = build.BuildId;
            Assert.Equal(EngineIndexerFixture.RepositoryCommit, build.PinnedCommit);
            fixture.Engine = await EngineIndexerFixture.CreateAsync(inputs, forge, fleet: true, containers: fixture.Containers,
                configure: builder => builder.TestServices(ProfileHost.Owner, services => services.AddSingleton(new EngineFleetReadinessTrace(fixture.Workspace))
                    .Configure<Grpc.AspNetCore.Server.GrpcServiceOptions>(options => options.Interceptors.Add<EngineFleetReadinessTrace>())));
            await fixture.Engine.StartWorkerAsync();
            await Eventual.UntilAsync(async () =>
            {
                await using var db = forge.Identity.TenantDb(); var current = await db.IndexBuilds.SingleAsync();
                return current.State is IndexBuildState.Accepted or IndexBuildState.Failed;
            }, "published worker acceptance for octokit/octokit.net", TimeSpan.FromMinutes(4));
            await using (var db = forge.Identity.TenantDb())
            {
                var accepted = await db.IndexBuilds.SingleAsync(); var attempt = await db.IndexBuildAttempts.SingleAsync();
                var artifacts = await db.IndexArtifacts.ToArrayAsync();
                Assert.Equal(IndexBuildState.Accepted, accepted.State);
                Assert.Equal(EngineIndexerFixture.RepositoryCommit, accepted.PinnedCommit); Assert.Equal(1, accepted.CurrentAttemptNumber);
                Assert.Equal(IndexAttemptState.Accepted, attempt.State); Assert.NotNull(attempt.CompletionId);
                Assert.True(artifacts.Count(x => x.Kind == IndexArtifactKind.Shard) > 1, "The real repository must produce multiple shards.");
                Assert.Contains(artifacts, x => x.Kind == IndexArtifactKind.Dependencies);
                Assert.Equal(build.BuildId, (await db.RepositoryPublications.SingleAsync()).TargetBuildId);
                Assert.Equal(build.BuildId, (await db.DependencyProjections.SingleAsync()).DesiredBuildId);
                Assert.Single(await db.AuditEvents.Where(x => x.Action == "indexing.build.accepted").ToArrayAsync());
                foreach (var artifact in artifacts)
                {
                    var bytes = await File.ReadAllBytesAsync(Path.Combine(fixture.Engine.Control.Artifacts.Root, artifact.StorageKey));
                    Assert.Equal(artifact.ContentHash, System.Security.Cryptography.SHA256.HashData(bytes));
                    Assert.Equal(artifact.SizeBytes, bytes.LongLength);
                }
                await File.WriteAllTextAsync(Path.Combine(fixture.Workspace, "accepted.json"), JsonSerializer.Serialize(new {
                    repository = "octokit/octokit.net", commit = EngineIndexerFixture.RepositoryCommit,
                    shards = artifacts.Count(x => x.Kind == IndexArtifactKind.Shard), artifacts = artifacts.Length,
                    bytes = artifacts.Sum(x => x.SizeBytes), attempt = accepted.CurrentAttemptNumber }));
            }
            fixture.Nodes = new(inputs, fixture.Containers, fixture.Engine.Control, fixture._certificates);
            return fixture;
        }
        catch { await fixture.DisposeAsync(); throw; }
    }

    public async Task<TestProcessResult> AdminAsync(string[] command, object configuration)
    {
        var keys = Path.Combine(Workspace, "keys"); Directory.CreateDirectory(keys);
        await File.WriteAllTextAsync(Path.Combine(keys, "active-key"), "forge-test");
        await File.WriteAllBytesAsync(Path.Combine(keys, "forge-test.key"), Convert.FromBase64String(Forge.ProcessConfiguration.EncryptionKey));
        var path = Path.Combine(Workspace, "fleet-admin.json");
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(configuration));
        var environment = new Dictionary<string, string> { ["CORFEDO_ConnectionStrings__Migration"] = Forge.Identity.Database.ConnectionString,
            ["CORFEDO_Secrets__KeyDirectory"] = keys };
        var result = await TestProcess.RunAsync("dotnet", [typeof(EngineNodeCommand).Assembly.Location, .. command, "--configuration", path],
            environment, "", TimeSpan.FromSeconds(30));
        Assert.True(result.ExitCode == 0, $"Fleet setup command failed: {string.Join(' ', command)}; exit={result.ExitCode}.");
        return result;
    }

    public async Task RunAsync(EngineFleetChecks? checks = null)
    {
        var root = Workspace; var forge = Forge; var control = Engine.Control; var request = Request; var firstBuild = FirstBuild; var certificates = _certificates;
        await AdminAsync(["serving-policy", "configure"], new ServingPolicyConfiguration { ExpectedRevision = 1, RetentionSeconds = 30 });
        await Nodes.StartAsync();
        async Task WaitPublishedAsync(Guid build) => await Eventual.UntilAsync(async () =>
        {
            await using var db = forge.Identity.TenantDb();
            return await db.RepositoryPublications.AnyAsync(p => p.ServingBuildId == build);
        }, "real complete code publication", TimeSpan.FromSeconds(100));
        await WaitPublishedAsync(firstBuild);
        async Task<string> NodeForAsync(Guid build)
        {
            await using var db = forge.Identity.TenantDb();
            return Assert.Single(await db.DesiredPlacements.Where(p => p.BuildId == build && p.Kind == IndexArtifactKind.Shard)
                .Select(p => p.NodeId).Distinct().ToArrayAsync());
        }
        SocketsHttpHandler MutualTls(System.Security.Cryptography.X509Certificates.X509Certificate2 client)
        {
            var handler = new SocketsHttpHandler();
            handler.SslOptions.ClientCertificates = [client];
            handler.SslOptions.RemoteCertificateValidationCallback = (_, server, _, errors) => TestCertificates.Trusts(certificates.Root, server, errors);
            return handler;
        }
        // The shard placements in the node's own latest readiness report, as Control recorded it; null until that report is exact for the
        // node's current incarnation at its current assignment snapshot. Control keeps no placement the node did not report.
        async Task<ObservedPlacement[]?> ReportedAsync(string id)
        {
            await using (var system = forge.Identity.SystemDb())
            {
                var node = await system.EngineNodes.SingleAsync(n => n.NodeId == id);
                var manifest = await system.NodeManifests.SingleAsync(m => m.NodeId == id);
                if (manifest.ReadinessIncarnation != node.Incarnation || manifest.ReadinessRevision != manifest.Revision) return null;
            }
            await using var db = forge.Identity.TenantDb();
            return await db.ObservedPlacements.Where(p => p.NodeId == id && p.Kind == IndexArtifactKind.Shard).ToArrayAsync();
        }
        // The node holds exactly the shards of these builds, all ready. Readiness reaches Control with the node's next report.
        async Task CheckLoadedAsync(string id, params Guid[] builds) => await Eventual.UntilAsync(async () =>
        {
            var (canonical, reported) = await ShardsAsync(id, builds);
            Assert.NotNull(reported);
            Assert.Equal(canonical.Order(), reported.Select(p => (p.BuildId, p.Ordinal)).Order());
            Assert.All(reported, p => Assert.Equal(ObservedPlacementState.Ready, p.State));
            return true;
        }, $"{id} reports exactly the ready shards of its builds", TimeSpan.FromSeconds(15));
        async Task<bool> HoldsOnlyAsync(string id, params Guid[] builds)
        {
            var (canonical, reported) = await ShardsAsync(id, builds);
            return reported is not null && canonical.Order().SequenceEqual(reported.Select(p => (p.BuildId, p.Ordinal)).Order());
        }
        async Task<((Guid BuildId, int Ordinal)[] Canonical, ObservedPlacement[]? Reported)> ShardsAsync(string id, Guid[] builds)
        {
            await using var db = forge.Identity.TenantDb();
            var canonical = await db.IndexArtifacts.Where(a => builds.Contains(a.BuildId) && a.Kind == IndexArtifactKind.Shard)
                .Select(a => new { a.BuildId, a.Ordinal }).ToArrayAsync();
            return ([.. canonical.Select(a => (a.BuildId, a.Ordinal))], await ReportedAsync(id));
        }
        var oldNode = await NodeForAsync(firstBuild); await CheckLoadedAsync(oldNode, firstBuild);
        if (checks is not null) await WaitForReadReadyAsync(firstBuild);
        if (checks?.FirstPublication is not null) await checks.FirstPublication(firstBuild);
        async Task<RepositoryReadRoute> RouteAsync() => Assert.Single((await forge.GatewayReads.PrepareAsync(new PrepareCodeRead { RepositoryIds = [request.RepositoryId] })).Repositories);
        async Task<EngineNodeStatus> StatusAsync(string id, string action = "status") => JsonSerializer.Deserialize<EngineNodeStatus>(
            (await AdminAsync(["engine-node", action], new { NodeId = id })).StandardOutput,
            new JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } })!;
        var replacements = 0;
        // A real node replacement after a revocation: the stopped node is revoked, gets a certificate issued after the revocation and returns
        // as a new incarnation, while Control refuses the old certificate. R=1 exposes an outage and R=2 a surviving complete route.
        async Task RotateAsync(string id, Guid build, string? survivor)
        {
            var before = await StatusAsync(id);
            await CheckLoadedAsync(id, build);
            ++replacements;
            var stopped = Nodes.StopAsync(id);
            var outageObserved = false;
            await Eventual.UntilAsync(async () =>
            {
                if (survivor is null) outageObserved |= (await RouteAsync()).Node is null;
                return stopped.IsCompleted;
            },
                "gracefully stop only the replaced engine", TimeSpan.FromSeconds(40));
            Assert.Equal(0, await stopped);
            if (survivor is null) Assert.True(outageObserved, "R=1 must expose loss of its sole READY copy before recovery.");
            else
            {
                await Eventual.UntilAsync(async () => (await RouteAsync()).Node?.NodeId == survivor,
                    "R=2 retains the other complete READY replica", TimeSpan.FromSeconds(10));
                await CheckLoadedAsync(survivor, build);
                if (checks?.SurvivingReplica is not null) await checks.SurvivingReplica(build, survivor);
            }
            var revoked = await StatusAsync(id, "revoke");
            Assert.False(revoked.Admitted);
            using var old = certificates.IssueEngine("search", id, notBefore: revoked.RevokedBefore!.Value.AddMinutes(-1));
            // Certificate times have whole seconds; the replacement is issued after the revocation.
            var issued = DateTimeOffset.FromUnixTimeSeconds(revoked.RevokedBefore.Value.ToUnixTimeSeconds() + 1);
            using var replacement = certificates.IssueEngine("search", id, notBefore: issued);
            await Task.Delay(issued - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(100) is { Ticks: > 0 } wait ? wait : TimeSpan.Zero);
            Nodes.ReplaceIdentity(id, replacement);
            await Nodes.RestartAsync(id);
            await Eventual.UntilAsync(async () =>
            {
                var current = await StatusAsync(id);
                if (current.Incarnation == before.Incarnation || !current.Admitted) return false;
                // With one replica, Control may have repaired onto the spare. Stable placement does not move it back.
                if (survivor is null) return await ReportedAsync(id) is not null;
                await CheckLoadedAsync(id, build);
                return true;
            }, "the restarted engine is admitted again with its replacement certificate", TimeSpan.FromSeconds(90));
            await Eventual.UntilAsync(async () => (await RouteAsync()).Node is not null,
                "Gateway sees the restored route without restarting", TimeSpan.FromSeconds(15));
            var restored = await RouteAsync(); Assert.Equal(build, restored.BuildId);
            await CheckLoadedAsync(restored.Node!.NodeId, build);
            // A certificate issued before the revocation is refused for the current incarnation, which a stale one could not reach.
            var current = await StatusAsync(id);
            using var oldChannel = GrpcChannel.ForAddress(Engine.Control.Address, new() { HttpHandler = MutualTls(old), DisposeHttpClient = true });
            var stale = await Assert.ThrowsAsync<RpcException>(async () => await new EngineNodeLifecycle.EngineNodeLifecycleClient(oldChannel).HeartbeatAsync(new()
                { Node = new() { NodeId = id, Incarnation = EngineGuid.ToBytes(current.Incarnation) }, Sequence = 999999 }, deadline: DateTime.UtcNow.AddSeconds(5)));
            Assert.Equal(StatusCode.Unauthenticated, stale.StatusCode);
        }
        await RotateAsync(oldNode, firstBuild, null);
        oldNode = await NodeForAsync(firstBuild);
        var replacement = (await forge.Gateway(false).InvokeAsync(request with { IdempotencyKey = Guid.NewGuid() }, forge.Identity.Authority)).Build;
        await Eventual.UntilAsync(async () =>
        {
            await using var db = forge.Identity.TenantDb();
            var build = await db.IndexBuilds.SingleAsync(b => b.BuildId == replacement.BuildId);
            Assert.NotEqual(IndexBuildState.Failed, build.State);
            return build.State == IndexBuildState.Accepted;
        }, "second real build in the same canonical repository", TimeSpan.FromMinutes(4));
        Task<int>? workerStop = checks?.MultiRepository is null ? Engine.StopWorkerAsync() : null;
        await Eventual.UntilAsync(async () =>
        {
            await using var db = forge.Identity.TenantDb();
            return await db.RepositoryPublications.AnyAsync(p => p.ServingBuildId == replacement.BuildId);
        }, "replacement exact READY and atomic code cutover", TimeSpan.FromSeconds(60));
        // The replacement is placed beside the serving build, whose node has room for both; the other node stays empty.
        Assert.Equal(oldNode, await NodeForAsync(replacement.BuildId));
        var newNode = oldNode == "fleet-0" ? "fleet-1" : "fleet-0";
        await CheckLoadedAsync(oldNode, firstBuild, replacement.BuildId);
        DateTimeOffset retirement;
        await using (var db = forge.Identity.TenantDb())
        {
            var publication = await db.RepositoryPublications.SingleAsync();
            Assert.Equal(firstBuild, publication.RetainedBuildId); retirement = publication.RetainUntil!.Value;
            Assert.Equal(publication.PublishedAt!.Value.AddSeconds(30), retirement);
        }
        await WaitPublishedAsync(replacement.BuildId);
        if (checks is not null)
        {
            await WaitForReadReadyAsync(replacement.BuildId);
            await WaitForReadReadyAsync(firstBuild);
        }
        if (checks?.Replacement is not null) await checks.Replacement(replacement.BuildId);
        // Retained placements stay desired for the longest read deadline after RetainUntil.
        var retentionEnd = retirement.AddMilliseconds(Corfedo.Contracts.Search.CodeReadLimits.MaximumDeadlineMilliseconds);
        await Eventual.UntilAsync(async () =>
        {
            await using var db = forge.Identity.TenantDb();
            if (await db.DesiredPlacements.AnyAsync(p => p.BuildId == firstBuild && p.Kind == IndexArtifactKind.Shard)) return false;
            return await HoldsOnlyAsync(oldNode, replacement.BuildId);
        }, "natural retirement and actual engine unload of the retained build only",
            retentionEnd - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(60));
        if (checks?.MissingBuilds is not null) await checks.MissingBuilds(replacement.BuildId, newNode);
        await AdminAsync(["serving-policy", "configure"], new ServingPolicyConfiguration
            { ExpectedRevision = 2, RetentionSeconds = 30, ReplicaCount = 2 });
        await Eventual.UntilAsync(async () =>
        {
            await CheckLoadedAsync(oldNode, replacement.BuildId); await CheckLoadedAsync(newNode, replacement.BuildId);
            await using var db = forge.Identity.TenantDb();
            return (await db.RepositoryReconciliations.SingleAsync()).ServingReadyReplicaCount == 2;
        }, "Control repairs the published build to two complete real replicas", TimeSpan.FromSeconds(90));
        await RotateAsync(oldNode, replacement.BuildId, newNode);
        await RotateAsync(newNode, replacement.BuildId, oldNode);
        if (checks?.MultiRepository is not null)
        {
            await AdminAsync(["serving-policy", "configure"], new ServingPolicyConfiguration
                { ExpectedRevision = 3, RetentionSeconds = 30, ReplicaCount = 1 });
            var additional = await EngineAdditionalRepositories.AcceptAsync(forge);
            workerStop = Engine.StopWorkerAsync();
            await checks.MultiRepository(additional);
            var actual = new List<ulong>();
            foreach (var id in new[] { oldNode, newNode })
            {
                ObservedPlacement[]? reported = null;
                await Eventual.UntilAsync(async () => (reported = await ReportedAsync(id)) is not null, $"an exact readiness report from {id}",
                    TimeSpan.FromSeconds(15));
                var repositories = reported!.Select(p => (ulong)p.RepositoryId).Distinct().ToArray();
                Assert.InRange(repositories.Length, 1, 2); actual.AddRange(repositories);
            }
            Assert.Equal(additional.Prepend(request.RepositoryId).Select(x => (ulong)x).Order(), actual.Distinct().Order());
            foreach (var id in additional)
            {
                await using var db = forge.Identity.TenantDb(); var extra = await db.Repositories.SingleAsync(x => x.RepositoryId == id);
                await forge.Gateway(false).InvokeAsync(new DeleteRepositoryRequest { RepositoryId = id, ExpectedRevision = extra.Revision }, forge.Identity.Authority);
            }
        }
        long revision;
        await using (var db = forge.Identity.TenantDb()) revision = (await db.Repositories.SingleAsync(x => x.RepositoryId == request.RepositoryId)).Revision;
        await forge.Gateway(true).InvokeAsync(new DeleteRepositoryRequest { RepositoryId = request.RepositoryId, ExpectedRevision = revision }, forge.Identity.Authority);
        if (checks?.Deletion is not null) await checks.Deletion(root);
        await Eventual.UntilAsync(async () =>
        {
            await using var db = forge.Identity.TenantDb();
            if (await db.DesiredPlacements.AnyAsync() || await db.RepositoryPublications.AnyAsync(p => p.ServingBuildId != null)) return false;
            await using var nodes = forge.Identity.SystemDb();
            if (await (from manifest in nodes.NodeManifests join node in nodes.EngineNodes on manifest.NodeId equals node.NodeId
                where (node.NodeId == oldNode || node.NodeId == newNode) && manifest.ReadinessRevision == manifest.Revision
                    && manifest.ReadinessIncarnation == node.Incarnation
                select manifest.NodeId).CountAsync() != 2) return false;
            return (await ReportedAsync(oldNode))?.Length == 0 && (await ReportedAsync(newNode))?.Length == 0;
        }, "canonical deletion unloads both real nodes", TimeSpan.FromSeconds(60));
        await using (var db = forge.Identity.TenantDb())
        {
            var cleanup = await db.RepositoryCleanupIntents.SingleAsync(x => x.RepositoryId == request.RepositoryId); Assert.True(cleanup.ArtifactCleanupPending);
            Assert.True(cleanup.ProjectionCleanupPending); Assert.Equal(2, await db.AuditEvents.CountAsync(a => a.Action == "serving.build.published" && (a.SubjectKey == firstBuild.ToString("D") || a.SubjectKey == replacement.BuildId.ToString("D"))));
        }
        await File.WriteAllTextAsync(Path.Combine(root, "fleet-result.json"), JsonSerializer.Serialize(new
        {
            first_build = firstBuild, replacement_build = replacement.BuildId, old_node = oldNode, new_node = newNode,
            retention_seconds = 30, retirement, authenticated_admin = true,
            deletion_unloaded = true, gateway_query_qualification = checks is not null, revocation_replacement_qualification = true,
            replacements, r1_restart_unavailable = true, r2_restart_survivor = true
        }));
        Assert.Equal(0, await workerStop!);
        foreach (var id in new[] { "fleet-0", "fleet-1" }) Assert.Equal(0, await Nodes.StopAsync(id));
    }
    private async Task WaitForReadReadyAsync(Guid build)
    {
        string name;
        await using (var db = Forge.Identity.SystemDb())
        {
            var repository = await db.Repositories.IgnoreQueryFilters().SingleAsync(x => x.RepositoryId == Request.RepositoryId);
            name = Corfedo.Contracts.Search.CodeRepositoryName.Canonical(repository.ForgeOrigin, repository.CurrentName);
        }
        await Eventual.UntilAsync(async () =>
        {
            var read = await Forge.GatewayReads.PrepareAsync(new PrepareCodeRead { Address = new() { Repository = name }, ContinuedBuild = build });
            return read.Repositories.Single().Replicas.Count != 0;
        }, "current complete READY for the exact published or retained build", TimeSpan.FromSeconds(15));
    }

    public async ValueTask DisposeAsync()
    {
        try { await Containers.DisposeAsync(); }
        finally
        {
            try { if (Engine is not null) await Engine.DisposeAsync(); }
            finally
            {
                try { if (Forge is not null) await Forge.DisposeAsync(); }
                finally
                {
                    try { if (_git is not null) await _git.DisposeAsync(); }
                    finally { _certificates.Dispose(); }
                }
            }
        }
    }
}
