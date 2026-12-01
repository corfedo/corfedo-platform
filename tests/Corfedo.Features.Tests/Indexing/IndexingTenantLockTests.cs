using Corfedo.Features.Fleet.Nodes;
using Corfedo.Testing.Hosting.Events;
using Corfedo.Features.Indexing.Recovery;
using BuildAssignment = Corfedo.Engine.Protocol.V1.BuildAssignment;
using Corfedo.Testing.Processes;
using Corfedo.Data.Entities.Catalog;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Sources.Forge;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Repositories;
using Corfedo.Features.Engine;
using Corfedo.Features.Indexing.Claims;
using Corfedo.Features.Indexing.Completion;

namespace Corfedo.Features.Tests.Indexing;

[Trait("Category", "Integration")]
public sealed class IndexingTenantLockTests
{
    private const long Budget = 268435456;
    private static Task<EngineControlFixture> Control(ForgeTestFixture forge) => EngineControlFixture.CreateAsync(TestOperations.Operations,
        identity: forge.Identity, configure: forge.ConfigureControl, files: forge.ControlFiles, runtime: forge.ControlRuntime, observed: forge.ControlObserved);
    private static ClaimBuildsRequest Claim(RegisterNodeRequest node) => new() { Node = node.Node, AvailableSlots = node.Indexer.Slots };
    private static ForgeCloneAccess Access(ForgeTestFixture forge) => new() { Repository = new() {
        ExternalRepositoryId = "42", Name = forge.BuildRepository.FullName, CloneUrl = forge.BuildRepository.CloneUrl, Archived = false, Disabled = false, Fork = false, Visibility = RepositoryVisibility.Private } };

    // Every indexing transition that only checks tenant eligibility must finish while another transaction holds a shared tenant lock.
    // Repository/attempt serialization and completion accounting remain active; the lock cannot silently become exclusive.
    [Theory]
    [InlineData("request")] [InlineData("reserve")] [InlineData("assign")] [InlineData("defer")]
    [InlineData("renew")] [InlineData("progress")] [InlineData("receipt")] [InlineData("finalize")] [InlineData("recover")]
    public async Task Indexing_eligibility_checks_share_tenant_admission(string operation)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await Control(forge);
        var request = await forge.CreateBuildRequestAsync(); var snapshot = (await forge.Gateway(false).InvokeAsync(request, forge.Identity.Authority, TestContext.Current.CancellationToken)).Build;
        var candidate = new BuildCandidate { TenantId = forge.Identity.Tenant, RepositoryId = request.RepositoryId, BuildId = snapshot.BuildId };
        var node = EngineControlFixture.Registration(); await control.Client.RegisterNodeAsync(node, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        PreparedBuildClaim? prepared = null; BuildAssignment? assignment = null; CompleteBuildRequest? completion = null;
        if (operation is not ("request" or "reserve")) {
            prepared = await control.Destination.InvokeSystemAsync(new ReserveBuildClaim { Caller = EngineControlFixture.Caller(), Candidate = candidate, Input = Claim(node) }, TestContext.Current.CancellationToken); Assert.NotNull(prepared);
            if (operation is not ("assign" or "defer")) {
                assignment = await control.Destination.InvokeSystemAsync(new CommitBuildClaim { Caller = EngineControlFixture.Caller(), Input = Claim(node), Prepared = prepared, Access = Access(forge) }, TestContext.Current.CancellationToken); Assert.NotNull(assignment);
            }
        }
        if (operation is "receipt" or "finalize") {
            var files = control.Artifacts; files.Content = assignment!.Content.Clone(); files.Prefix = assignment.OutputKeyPrefix;
            completion = new() { CompletionId = EngineGuid.ToBytes(Guid.NewGuid()), Authority = new() {
                Node = node.Node, Build = assignment.Content.Build },
                Manifest = files.Manifest(files.Shards().Concat([files.Write(ArtifactKind.Dependencies)]), datasets: true) };
            if (operation == "finalize") Assert.Equal(CompletionDecision.Received, (await control.Destination.InvokeSystemAsync(new CompleteEngineBuild { Caller = EngineControlFixture.Caller(), Input = completion }, cancellationToken: TestContext.Current.CancellationToken)).Decision);
        }
        await using var reader = forge.Identity.TenantDb(); await using var transaction = await reader.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await reader.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM identity.tenant_access WHERE \"TenantId\" = {candidate.TenantId} FOR SHARE", cancellationToken: TestContext.Current.CancellationToken);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8)); var ct = timeout.Token;
        try {
            switch (operation) {
                case "request": forge.Commit = new('c', 40); Assert.NotEqual(snapshot.BuildId, ((await forge.Gateway(false).InvokeAsync(request with { IdempotencyKey = Guid.NewGuid() }, forge.Identity.Authority, ct)).Build).BuildId); break;
                case "reserve": Assert.NotNull(await control.Destination.InvokeSystemAsync(new ReserveBuildClaim { Caller = EngineControlFixture.Caller(), Candidate = candidate, Input = Claim(node) }, ct)); break;
                case "assign": Assert.NotNull(await control.Destination.InvokeSystemAsync(new CommitBuildClaim { Caller = EngineControlFixture.Caller(), Input = Claim(node), Prepared = prepared!, Access = Access(forge) }, ct)); break;
                case "defer": Assert.True(await control.Destination.InvokeSystemAsync(new DeferBuildClaim { Prepared = prepared! }, ct)); break;
                case "renew": case "progress":
                    Assert.Equal(LeaseDecision.Accepted, (await control.Destination.InvokeSystemAsync(new UpdateEngineAttempt { Caller = EngineControlFixture.Caller(),
                        Authority = new() { Node = node.Node, Build = assignment!.Content.Build },
                        Progress = operation == "progress" ? new() { Phase = BuildPhase.Indexing, FilesProcessed = 1 } : null,
                        Sequence = operation == "progress" ? 1UL : 0 }, cancellationToken: ct)).Decision); break;
                case "receipt": Assert.Equal(CompletionDecision.Received, (await control.Destination.InvokeSystemAsync(new CompleteEngineBuild { Caller = EngineControlFixture.Caller(), Input = completion! }, cancellationToken: ct)).Decision); break;
                case "finalize": await control.ProcessCompletionsAsync(ct); break;
                case "recover": await BuildLeaseRecords.ExpireAsync(control, ct); break;
            }
        }
        finally { await transaction.RollbackAsync(TestContext.Current.CancellationToken); }
        await using var check = forge.Identity.TenantDb();
        if (operation == "finalize") {
            Assert.Equal(IndexBuildState.Accepted, (await check.IndexBuilds.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State); Assert.Equal(5, await check.IndexArtifacts.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
        var attempts = await check.IndexBuildAttempts.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken); var capacity = await check.CompletionCapacities.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(attempts.Count(x => x.CompletionCapacityHeld), capacity.Outstanding);
        Assert.Equal(attempts.Sum(x => x.StorageChargeBytes), capacity.ChargeBytes);
       
    }

    // Hold one repository row while its worker renewal already holds shared tenant admission. A different worker/repository
    // in the same tenant must still renew, proving production operations can progress independently under actual row contention.
    [Fact]
    public async Task Unrelated_repositories_renew_concurrently_while_one_waits_for_its_repository()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register, observeSessions: true);
        forge.Pages[1] = new() { HasMore = false, Repositories = [ForgeTestFixture.Repository(42), ForgeTestFixture.Repository(43)] };
        forge.BuildRepositories.Add("42", ForgeTestFixture.Repository(42)); forge.BuildRepositories.Add("43", ForgeTestFixture.Repository(43));
        var rule = await forge.CreateRuleAsync();
        await forge.DiscoverAsync(rule);
        foreach (var repository in (await forge.Gateway(false).InvokeAsync(new ListRepositoriesRequest(), forge.Identity.Authority, TestContext.Current.CancellationToken)).Repositories)
            await forge.Gateway(false).InvokeAsync(new RequestIndexBuildRequest { RepositoryId = repository.RepositoryId, ExpectedConfigurationRevision = 1, IdempotencyKey = Guid.NewGuid() }, forge.Identity.Authority, TestContext.Current.CancellationToken);
        await using var control = await Control(forge);
        var first = EngineControlFixture.Registration(); var second = EngineControlFixture.Registration(); second.Node.NodeId = "independent-worker";
        // Controlled node identities exercise the production domain handlers; this is not actual Rust qualification.
        foreach (var node in new[] { first, second }) Assert.Equal(LifecycleDecision.Accepted, (await control.Destination.InvokeSystemAsync(new RegisterEngineNode { Caller = EngineControlFixture.Caller(node.Node, node.Role), Input = node }, cancellationToken: TestContext.Current.CancellationToken)).Decision);
        var a = Assert.Single((await control.Destination.InvokeSystemAsync(new ClaimEngineBuild { Caller = EngineControlFixture.Caller(first.Node), Input = Claim(first) }, cancellationToken: TestContext.Current.CancellationToken)).Assignments);
        var b = Assert.Single((await control.Destination.InvokeSystemAsync(new ClaimEngineBuild { Caller = EngineControlFixture.Caller(second.Node), Input = Claim(second) }, cancellationToken: TestContext.Current.CancellationToken)).Assignments);
        await using var blocker = forge.Identity.TenantDb(); await using var transaction = await blocker.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await blocker.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM catalog.repositories WHERE \"RepositoryId\" = {(long)a.Content.RepositoryId} FOR UPDATE", cancellationToken: TestContext.Current.CancellationToken);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var waiting = control.Destination.InvokeSystemAsync(new UpdateEngineAttempt { Caller = EngineControlFixture.Caller(first.Node), Authority = new() { Node = first.Node, Build = a.Content.Build } }, cancellationToken: timeout.Token).AsTask();
        try {
            await WaitForLock(forge);
            Assert.Equal(LeaseDecision.Accepted, (await control.Destination.InvokeSystemAsync(new UpdateEngineAttempt { Caller = EngineControlFixture.Caller(second.Node),
                Authority = new() { Node = second.Node, Build = b.Content.Build } }, cancellationToken: timeout.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).Decision);
            Assert.False(waiting.IsCompleted);
        }
        finally { await transaction.RollbackAsync(TestContext.Current.CancellationToken); }
        Assert.Equal(LeaseDecision.Accepted, (await waiting).Decision);
        await using var check = forge.Identity.TenantDb(); var capacity = await check.CompletionCapacities.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, capacity.Outstanding); Assert.Equal(2 * Budget, capacity.ChargeBytes);
    }

    // An exclusive tenant suspension commits while receipt/finalization waits for admission. Fresh receipt must be fenced;
    // already-received work must be revoked without artifacts/target/event acceptance, releasing the count once and retaining possible bytes.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Exclusive_suspension_fences_waiting_receipt_and_final_acceptance(bool received)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register, observeSessions: true); await using var control = await Control(forge);
        var (_, input) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control);
        if (received) Assert.Equal(CompletionDecision.Received, (await control.Destination.InvokeSystemAsync(new CompleteEngineBuild { Caller = EngineControlFixture.Caller(), Input = input }, cancellationToken: TestContext.Current.CancellationToken)).Decision);
        await using var fence = forge.Identity.TenantDb(); await using var transaction = await fence.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await fence.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM identity.tenant_access WHERE \"TenantId\" = {forge.Identity.Tenant} FOR UPDATE", cancellationToken: TestContext.Current.CancellationToken);
        // Controlled suspension uses the documented exclusive admission fence; no new tenant-management API is introduced.
        (await fence.Tenants.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State = TenantState.Suspended; await fence.SaveChangesAsync(TestContext.Current.CancellationToken);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        Task operation = received ? control.ProcessCompletionsAsync(timeout.Token) : Task.Run(async () => Assert.Equal(CompletionDecision.Fenced,
            (await control.Destination.InvokeSystemAsync(new CompleteEngineBuild { Caller = EngineControlFixture.Caller(), Input = input }, cancellationToken: timeout.Token)).Decision), TestContext.Current.CancellationToken);
        try { await WaitForLock(forge); Assert.False(operation.IsCompleted); }
        finally { await transaction.CommitAsync(TestContext.Current.CancellationToken); }
        await operation.WaitAsync(timeout.Token);
        if (!received) await BuildLeaseRecords.ExpireAsync(control, TestContext.Current.CancellationToken);
        await using var check = forge.Identity.TenantDb(); var attempt = await check.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(received ? IndexAttemptState.Revoked : IndexAttemptState.Expired, attempt.State);
        Assert.Empty(await check.IndexArtifacts.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Empty(await check.RepositoryPublications.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await check.DependencyProjections.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Empty(await check.AuditEvents.Where(x => x.Action == "indexing.build.accepted").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, await Corfedo.Testing.Hosting.Events.EventJobs.PublishedAsync(check, Corfedo.Features.Fleet.Reconciliation.FleetSubscriptions.BuildAccepted, TestContext.Current.CancellationToken));
        var capacity = await check.CompletionCapacities.SingleAsync(cancellationToken: TestContext.Current.CancellationToken); Assert.Equal(0, capacity.Outstanding);
        Assert.Equal(Budget, capacity.ChargeBytes);
        Assert.Equal(received ? CompletionDecision.Revoked : CompletionDecision.Fenced,
            (await control.Destination.InvokeSystemAsync(new CompleteEngineBuild { Caller = EngineControlFixture.Caller(), Input = input }, cancellationToken: TestContext.Current.CancellationToken)).Decision);
    }

    // Pause the production deletion after SQL save while it holds the exclusive tenant fence. A concurrent receipt or
    // already-owned validator must wait, then observe deletion without accepting artifacts, restoring a target or releasing capacity twice.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Canonical_deletion_fences_concurrent_receipt_and_owned_validation(bool received)
    {
        var gate = new DeletionCommitGate();
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register, gate, observeSessions: true); await using var control = await Control(forge);
        var (_, input) = await Corfedo.Testing.Hosting.Fleet.BuildAssignment.AssignAsync(forge, control);
        CompletionClaim? claim = null;
        if (received) {
            Assert.Equal(CompletionDecision.Received, (await control.Destination.InvokeSystemAsync(new CompleteEngineBuild { Caller = EngineControlFixture.Caller(), Input = input }, cancellationToken: TestContext.Current.CancellationToken)).Decision);
            claim = Assert.Single(await ValidationClaims.ClaimAsync(control, cancellationToken: TestContext.Current.CancellationToken));
        }
        long revision;
        await using (var db = forge.Identity.TenantDb()) revision = (await db.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var deleting = forge.Gateway(false).InvokeAsync(new DeleteRepositoryRequest { RepositoryId = (long)input.Manifest.Content.RepositoryId, ExpectedRevision = revision }, forge.Identity.Authority, timeout.Token).AsTask();
        Task completion = Task.CompletedTask;
        try {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            completion = received
                ? new CompletionValidationHandler(control.Destination, control.Artifacts.Storage).ProcessAsync(claim!.Lease, claim.TenantId, timeout.Token)
                : Task.Run(async () => Assert.Equal(CompletionDecision.Fenced, (await control.Destination.InvokeSystemAsync(new CompleteEngineBuild { Caller = EngineControlFixture.Caller(), Input = input }, cancellationToken: timeout.Token)).Decision), TestContext.Current.CancellationToken);
            await WaitForLock(forge); Assert.False(completion.IsCompleted);
        }
        finally { gate.Release.TrySetResult(); }
        var deleted = await deleting; await completion.WaitAsync(timeout.Token);
        await RepositoryDeletionEvents.DeliverAsync(control.Destination, forge.Identity.Tenant, deleted.RepositoryId, deleted.FenceRevision, TestContext.Current.CancellationToken);
        await using var check = forge.Identity.TenantDb();
        Assert.Equal(RepositoryLifecycle.Deleting, (await check.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Lifecycle);
        Assert.Equal(IndexAttemptState.Revoked, (await check.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Single(await check.RepositoryCleanupIntents.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Empty(await check.IndexArtifacts.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await check.RepositoryPublications.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Empty(await check.DependencyProjections.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await check.AuditEvents.Where(x => x.Action == "indexing.build.accepted").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        for (var repeat = 0; repeat < 2; repeat++) Assert.Equal(received ? CompletionDecision.Revoked : CompletionDecision.Fenced,
            (await control.Destination.InvokeSystemAsync(new CompleteEngineBuild { Caller = EngineControlFixture.Caller(), Input = input }, cancellationToken: TestContext.Current.CancellationToken)).Decision);
        var capacity = await check.CompletionCapacities.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken); Assert.Equal(0, capacity.Outstanding);
        Assert.Equal(Budget, capacity.ChargeBytes);
        Assert.Equal(0, await Corfedo.Testing.Hosting.Events.EventJobs.PublishedAsync(check, Corfedo.Features.Fleet.Reconciliation.FleetSubscriptions.BuildAccepted, TestContext.Current.CancellationToken));
    }

    private sealed class DeletionCommitGate : SaveChangesInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result, CancellationToken cancellationToken = default)
        {
            if (data.Context?.ChangeTracker.Entries<Repository>().Any(x => x.Entity.Lifecycle == RepositoryLifecycle.Deleting) == true) {
                Entered.TrySetResult(); await Release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            return result;
        }
    }

    private static Task WaitForLock(ForgeTestFixture forge) => Eventual.UntilAsync(async () => {
        await using var db = forge.Identity.SystemDb(); var name = new NpgsqlConnectionStringBuilder(forge.Observation.ConnectionString).ApplicationName;
        return await db.Database.SqlQuery<bool>($"SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND application_name = {name} AND wait_event_type = 'Lock') AS \"Value\"").SingleAsync();
    }, "indexing authority lock wait", TimeSpan.FromSeconds(5));
}
