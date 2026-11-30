using Corfedo.Data.Entities.Catalog;
using Corfedo.Testing.Containers;
using Corfedo.Testing.Hosting.EndToEnd;
using Corfedo.Testing.Processes;
using System.Security.Cryptography;
using System.Text.Json;
using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Repositories;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Features.Sources.Forge;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Indexing.EndToEnd;

internal static class IndexerCapacityScenario
{
    private static readonly string[] Nodes = IndexerCapacityControl.Nodes;
    public static async Task RunAsync(CancellationToken cancellationToken)
    {
        var inputs = EngineTestInputs.Read();
        var containers = new ContainerWorkspace(inputs.WorkspaceRoot);
        try { await RunCoreAsync(inputs, containers, cancellationToken); }
        finally
        {
            try { await containers.DisposeAsync(); }
            finally
            {
                var runtime = Path.Combine(containers.Workspace, "runtime");
                if (Directory.Exists(runtime)) Directory.Delete(runtime, recursive: true);
            }
        }
    }

    private static async Task RunCoreAsync(EngineTestInputs inputs,
        ContainerWorkspace containers, CancellationToken cancellationToken)
    {
        var root = containers.Workspace;
        await File.WriteAllTextAsync(Path.Combine(root, "system-roots.crt"),
            await containers.ReadImageFileAsync(inputs.Image, "/etc/ssl/certs/ca-certificates.crt"), cancellationToken);
        var workers = new Dictionary<string, IContainer>();
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register, origin: "https://github.com");
        forge.Commit = EngineIndexerFixture.RepositoryCommit;
        // Two catalogue identities intentionally use the same real Git input; only provider metadata is a fixture.
        var repositories = Enumerable.Range(1, 2).Select(i => new GitHubRepository { ExternalRepositoryId = 7528679 + i, GlobalId = "R_" + (7528679 + i).ToString(System.Globalization.CultureInfo.InvariantCulture),
            FullName = "octokit/octokit.net", CloneUrl = "https://github.com/octokit/octokit.net.git", Disabled = false, Archived = false, Fork = false, Visibility = RepositoryVisibility.Public }).ToArray();
        forge.Pages[1] = new() { Repositories = repositories, HasMore = false };
        foreach (var item in repositories) forge.BuildRepositories.Add(item.ExternalRepositoryId.ToString(), item);
        var rule = await forge.CreateRuleAsync();
        await forge.DiscoverAsync(rule);
        foreach (var repository in (await forge.Gateway(false).InvokeAsync(new ListRepositoriesRequest(), forge.Identity.Authority)).Repositories)
        {
            var configuration = (await forge.Gateway(false).InvokeAsync(new UpdateIndexConfigurationRequest { RepositoryId = repository.RepositoryId,
                ExpectedRevision = 1, RefSelector = "refs/heads/main", Settings = new RepositoryIndexSettings {
                    MaxFileBytes = 512 * 1024, MaxPartitionBytes = 8 * 1024 * 1024, ExcludeOverrides = ["**/bin/**", "**/obj/**"] } }, forge.Identity.Authority)).Configuration;
            await forge.Gateway(false).InvokeAsync(new RequestIndexBuildRequest { RepositoryId = repository.RepositoryId,
                ExpectedConfigurationRevision = configuration.Revision, IdempotencyKey = Guid.NewGuid() }, forge.Identity.Authority);
        }
        await using var control = await EngineControlFixture.CreateAsync(TestOperations.Operations, identity: forge.Identity, connection: forge.ObservedConnectionString,
            artifactRoot: Path.Combine(root, "artifacts"), time: TimeProvider.System, containerHost: inputs.ContainerHost, files: forge.ControlFiles, configure: builder => {
                forge.ConfigureControl(builder); IndexerCapacityControl.ConfigureProbe(builder, root);
            });
        await using (var db = forge.Identity.SystemDb())
        {
            var capacity = await db.CompletionCapacities.SingleAsync();
            capacity.MaximumOutstanding = 1; capacity.MaximumOutstandingPerTenant = 1;
            capacity.BudgetBytes = 600L * 1024 * 1024;
            await db.SaveChangesAsync();
        }
        var secondWorker = EngineControlFixture.Registration(); secondWorker.Node.NodeId = Nodes[1];
        var child = TestProcess.RunAsync("dotnet", [typeof(CapacityControlInput).Assembly.Location, "probe-worker-capacity-control"],
            new Dictionary<string, string> { ["CORFEDO_CRASH_TEST_POSTGRES"] = await forge.Identity.Database.CreateRuntimeConnectionAsync() },
            JsonSerializer.Serialize(new CapacityControlInput { Root = root, ContainerHost = inputs.ContainerHost, AuthenticationConnection = await forge.Identity.Database.CreateAuthenticationConnectionAsync(), Forge = forge.ProcessConfiguration, Storage = control.Artifacts.Settings }),
            TimeSpan.FromMinutes(9));
        try
        {
            await Eventual.UntilAsync(() => Task.FromResult(File.Exists(Path.Combine(root, "child-ready"))), "second Control process", TimeSpan.FromSeconds(40));
            await IndexerCapacityControl.WriteWorkerAsync(root, "config", Nodes[0], control.Address, control.RootCertificate, inputs.ContainerHost);
            await File.WriteAllTextAsync(Path.Combine(root, "ready"), "two Control processes ready");
            foreach (var node in Nodes)
            {
                var runtime = Path.Combine(root, "runtime", node); Directory.CreateDirectory(runtime);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(runtime, (UnixFileMode)511);
                var directory = node == Nodes[0] ? "config" : "config-2";
                workers[node] = await containers.StartAsync(node, ContainerWorkspace.Container(inputs.Image, 2048L << 20)
                    .WithEnvironment("GIT_SSL_CAINFO", "/etc/corfedo/ca.crt")
                    .WithEnvironment(await IndexerCapacityControl.ReadWorkerVariablesAsync(root, directory))
                    .WithBindMount(Path.Combine(root, directory), "/etc/corfedo", AccessMode.ReadOnly)
                    .WithBindMount(control.Artifacts.Root, "/artifacts")
                    .WithBindMount(runtime, "/var/lib/corfedo").WithCommand("indexer"));
            }

            await Eventual.UntilAsync(() => Task.FromResult(Nodes.All(x => File.Exists(Path.Combine(root, "claim-arrived-" + x)))),
                "both real workers competing for admission", TimeSpan.FromSeconds(40));
            await File.WriteAllTextAsync(Path.Combine(root, "claims-open"), "allow both production claim handlers");
            Guid firstBuild; string firstWorker; Guid oldIncarnation;
            await WaitForReceiptAsync(forge, 1);
            await using (var db = forge.Identity.TenantDb())
            {
                var attempt = await db.IndexBuildAttempts.SingleAsync();
                firstBuild = attempt.BuildId; firstWorker = attempt.WorkerId; oldIncarnation = attempt.WorkerIncarnation;
                await AssertHeldAsync(forge, 1, control.Artifacts.Options.MaximumBuildBytes);
                Assert.Empty(await db.IndexArtifacts.ToArrayAsync());
            }
            await File.WriteAllTextAsync(Path.Combine(root, "receipt-recorded"), "validation deliberately unavailable");
            await Eventual.UntilAsync(() => Task.FromResult(Nodes.All(x => File.Exists(Path.Combine(root, "refused-twice-" + x)))),
                "both workers refused repeatedly while Control owns one receipt", TimeSpan.FromSeconds(35));
            await Eventual.UntilAsync(() => Task.FromResult(Nodes.All(x => !Directory.EnumerateFiles(
                    Path.Combine(root, "runtime", x, "indexer", "outbox"), "*.pending").Any())),
                "actual worker outboxes retired after receipt", TimeSpan.FromSeconds(15));
            await File.WriteAllTextAsync(Path.Combine(root, "restart.json"), JsonSerializer.Serialize(new { node_id = firstWorker }));
            Assert.Equal(0, await ContainerWorkspace.StopAsync(workers[firstWorker]));
            await workers[firstWorker].StartAsync(cancellationToken);

            await Eventual.UntilAsync(async () => {
                await using var db = forge.Identity.SystemDb();
                return await db.EngineNodes.AnyAsync(x => x.NodeId == firstWorker && x.Incarnation != oldIncarnation && x.State == EngineNodeState.Active);
            }, "actual worker restart with a new incarnation and persistent runtime", TimeSpan.FromSeconds(60));
            await AssertHeldAsync(forge, 1, control.Artifacts.Options.MaximumBuildBytes);
            await control.ProcessCompletionsAsync();
            await WaitForReceiptAsync(forge, 2);
            await using (var db = forge.Identity.TenantDb())
            {
                Assert.Equal(IndexBuildState.Accepted, (await db.IndexBuilds.SingleAsync(x => x.BuildId == firstBuild)).State);
                var attempts = await db.IndexBuildAttempts.ToArrayAsync(); Assert.Equal(2, attempts.Length);
                Assert.Single(attempts, x => x.CompletionCapacityHeld);
                var capacity = await db.CompletionCapacities.SingleAsync(); Assert.Equal(1, capacity.Outstanding);
                Assert.Equal(attempts.Sum(x => x.StorageChargeBytes), capacity.ChargeBytes);
            }
            await control.ProcessCompletionsAsync();
            await using (var db = forge.Identity.TenantDb())
            {
                var attempts = await db.IndexBuildAttempts.ToArrayAsync(); Assert.All(attempts, x => Assert.Equal(IndexAttemptState.Accepted, x.State));
                // Each build has two shards and its dependencies, build manifest and credentials artifacts.
                var artifacts = await db.IndexArtifacts.ToArrayAsync(); Assert.Equal(10, artifacts.Length);
                Assert.Equal(2, await db.AuditEvents.CountAsync(x => x.Action == "indexing.completion.received"));
                Assert.Equal(2, await db.AuditEvents.CountAsync(x => x.Action == "indexing.build.accepted"));
                foreach (var artifact in artifacts)
                    Assert.Equal(artifact.ContentHash, SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(control.Artifacts.Root, artifact.StorageKey))));
                var capacity = await db.CompletionCapacities.SingleAsync(); Assert.Equal(0, capacity.Outstanding);
                Assert.Equal(artifacts.Sum(x => x.SizeBytes), capacity.ChargeBytes);
                await File.WriteAllTextAsync(Path.Combine(root, "accepted.json"), JsonSerializer.Serialize(new { scenario = "capacity", control_processes = 2,
                    real_workers = 2, maximum_outstanding = 1, maximum_per_tenant = 1, budget_bytes = capacity.BudgetBytes,
                    build_cap_bytes = control.Artifacts.Options.MaximumBuildBytes, build_state = "Accepted", builds = 2, attempts = 2,
                    artifacts = artifacts.Length, bytes = artifacts.Sum(x => x.SizeBytes), outstanding = capacity.Outstanding,
                    restarted_worker = firstWorker, refused_workers = Nodes, repository = "octokit/octokit.net", commit = EngineIndexerFixture.RepositoryCommit,
                    fault = "validation paused after durable receipt; provider metadata uses two identities for the same real Git source" }));
            }
            foreach (var worker in workers.Values)
            {
                Assert.Equal(0, await ContainerWorkspace.StopAsync(worker));
            }
            await File.WriteAllTextAsync(Path.Combine(root, "complete"), "verified");
        }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(root, "child-stop"), "stop");
            var result = await child; await File.WriteAllTextAsync(Path.Combine(root, "child-control.log"), result.Output);
            Assert.True(result.ExitCode == 0, result.Output);
        }
    }

    private static async Task AssertHeldAsync(ForgeTestFixture forge, int count, long bytes)
    {
        await using var db = forge.Identity.TenantDb(); var attempts = await db.IndexBuildAttempts.ToArrayAsync();
        Assert.Equal(count, attempts.Length); Assert.All(attempts, x => Assert.True(x.CompletionCapacityHeld));
        Assert.Equal(IndexAttemptState.Completing, Assert.Single(attempts).State);
        var capacity = await db.CompletionCapacities.SingleAsync(); Assert.Equal(count, capacity.Outstanding);
        Assert.Equal(bytes, capacity.ChargeBytes);
    }

    private static Task WaitForReceiptAsync(ForgeTestFixture forge, int count) => Eventual.UntilAsync(async () => {
        await using var db = forge.Identity.TenantDb(); var attempts = await db.IndexBuildAttempts.ToArrayAsync();
        Assert.True(attempts.Length <= count, "Admission must not create extra attempts.");
        return attempts.Length == count && attempts.Any(x => x.State == IndexAttemptState.Completing);
    }, "actual worker durable receipt " + count, TimeSpan.FromMinutes(3));

}
