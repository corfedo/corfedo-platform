using Corfedo.Troupe.Testing;
using Corfedo.Data.Entities.Catalog;
using System.Text.Json;
using Corfedo.Testing.Hosting.EndToEnd;
using Corfedo.Testing.Processes;
using Corfedo.Contracts.Repositories;
using Corfedo.Features.Sources.Forge;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Tests.Indexing.EndToEnd;

internal static class IndexerCompletionScenario
{
    public static async Task RunAsync(string scenario, CancellationToken cancellationToken)
    {
        var inputs = EngineTestInputs.Read();
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register, origin: "https://github.com", observeSessions: true);
        forge.Commit = EngineIndexerFixture.RepositoryCommit;
        forge.BuildRepository = new GitHubRepository { ExternalRepositoryId = 7528679, GlobalId = "R_7528679", FullName = "octokit/octokit.net",
            CloneUrl = "https://github.com/octokit/octokit.net.git", Archived = false, Disabled = false, Fork = false, Visibility = RepositoryVisibility.Private };
        forge.Pages[1] = new GitHubRepositoryPage { Repositories = [forge.BuildRepository], HasMore = false };
        var request = await forge.CreateBuildRequestAsync();
        var configuration = (await forge.Gateway(false).InvokeAsync(new UpdateIndexConfigurationRequest { RepositoryId = request.RepositoryId,
            ExpectedRevision = 1, RefSelector = "refs/heads/main", Settings = new RepositoryIndexSettings { MaxFileBytes = 512 * 1024,
                MaxPartitionBytes = 8 * 1024 * 1024, ExcludeOverrides = ["**/bin/**", "**/obj/**"] } }, forge.Identity.Authority, cancellationToken)).Configuration;
        var build = (await forge.Gateway(false).InvokeAsync(request with { ExpectedConfigurationRevision = configuration.Revision }, forge.Identity.Authority, cancellationToken)).Build;
        Assert.Equal(EngineIndexerFixture.RepositoryCommit, build.PinnedCommit);
        var fault = new CompletionLeaseFault(scenario, forge);
        await using var engine = await EngineIndexerFixture.CreateAsync(inputs, forge, interceptor: fault.Rollback, recovery: false,
            configure: builder => builder.TestServices(ProfileHost.Owner, services => services.AddSingleton(fault)
                .Configure<Grpc.AspNetCore.Server.GrpcServiceOptions>(options => options.Interceptors.Add<CompletionLeaseFault>())));
        fault.Control = engine.Control; fault.Time = TimeProvider.System;
        fault.WorkerOutbox = Path.Combine(engine.RuntimeDirectory, "indexer", "outbox"); fault.RunRoot = engine.Workspace;
        await engine.StartWorkerAsync(observableRuntime: true);
        var finished = fault.Finished.Task.WaitAsync(TimeSpan.FromMinutes(4), cancellationToken);
        if (scenario == "worker-removed")
        {
            await Eventual.UntilAsync(() => Task.FromResult(finished.IsCompleted || File.Exists(Path.Combine(engine.Workspace, "receipt-ready"))),
                "durable receipt and worker report retirement, or failed platform scenario", TimeSpan.FromSeconds(270));
            if (finished.IsCompleted) await finished;
            await engine.KillWorkerAndRemoveRuntimeAsync();
            await File.WriteAllTextAsync(Path.Combine(engine.Workspace, "worker-removed"), "worker killed; runtime directory removed", cancellationToken);
        }
        await finished;
        await Eventual.UntilAsync(() => Task.FromResult(!File.Exists(fault.Pending(fault.Original!))),
            "candidate worker removes terminal report", TimeSpan.FromSeconds(15));
        await fault.AssertAcceptedAsync();
        await using var db = forge.Identity.TenantDb();
        Assert.Equal(0, (await db.CompletionCapacities.SingleAsync(cancellationToken)).Outstanding);
        Assert.Single(await db.AuditEvents.Where(x => x.Action == "indexing.completion.received").ToArrayAsync(cancellationToken));
        // Artifact rows, not files: the response-loss scenario deletes the artifact root after acceptance.
        var artifacts = await db.IndexArtifacts.Select(x => x.SizeBytes).ToArrayAsync(cancellationToken);
        await File.WriteAllTextAsync(Path.Combine(engine.Workspace, "accepted.json"), JsonSerializer.Serialize(new
        {
            scenario, responses = fault.Responses, original_report_replayed_exactly = fault.Responses.Count > 1,
            worker_pending_removed = true, renewals_after_report = fault.RenewalsAfterReport,
            lease_remaining_ms_at_report = fault.LeaseRemainingMs, expiry_injection = scenario == "rpc-before-commit"
                ? "none; live original authority retries a rolled-back receipt" : "persisted lease set to past at explicit barrier",
            connections_while_queued = fault.ConnectionsWhileQueued, accepted_artifacts = artifacts.Length,
            artifact_bytes = artifacts.Sum(), build_state = (await db.IndexBuilds.SingleAsync(cancellationToken)).State.ToString(),
            repository = "octokit/octokit.net", commit = EngineIndexerFixture.RepositoryCommit
        }), cancellationToken);
        if (scenario == "worker-removed") Assert.Equal(137, await engine.WorkerExitCodeAsync());
        else Assert.Equal(0, await engine.StopWorkerAsync());
    }
}
