using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Catalog;
using BuildAssignment = Corfedo.Engine.Protocol.V1.BuildAssignment;
using Corfedo.Testing.Processes;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Google.Protobuf;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Sources.Forge;
using Corfedo.Runtime.Audit;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Repositories;
using Corfedo.Features.Engine;
using Corfedo.Features.Indexing.Claims;

namespace Corfedo.Features.Tests.Indexing.Claims;

[Collection("Indexing admission")]
[Trait("Category", "Integration")]
public sealed class BuildReservationTests
{
    private const long Budget = 268435456;
    // The tests expire reservations by ageing their leases, so Control's expiry pass reads them within half a second.
    private static Task<EngineControlFixture> Control(ForgeTestFixture forge) => EngineControlFixture.CreateAsync(TestOperations.Operations,
        identity: forge.Identity, configure: forge.ConfigureControl, files: forge.ControlFiles, runtime: forge.ControlRuntime, observed: forge.ControlObserved,
        workPolling: TimeSpan.FromMilliseconds(500));
    private static ClaimBuildsRequest Claim(RegisterNodeRequest node) => new() { Node = node.Node, AvailableSlots = node.Indexer.Slots };
    private static Task<ClaimBuildsResponse> ClaimAsync(EngineControlFixture control, RegisterNodeRequest node, CancellationToken ct = default) =>
        new BuildCoordinator.BuildCoordinatorClient(control.Channel).ClaimBuildsAsync(Claim(node), control.Headers(), cancellationToken: ct).ResponseAsync;
    private static async Task<BuildCandidate> BuildAsync(ForgeTestFixture forge)
    {
        var request = await forge.CreateBuildRequestAsync(); var build = (await forge.Gateway(false).InvokeAsync(request, forge.Identity.Authority)).Build;
        return new() { TenantId = forge.Identity.Tenant, RepositoryId = request.RepositoryId, BuildId = build.BuildId };
    }
    private static ForgeCloneAccess Access(ForgeTestFixture forge) => new() { Repository = new() {
        ExternalRepositoryId = "42", Name = forge.BuildRepository.FullName, CloneUrl = forge.BuildRepository.CloneUrl, Archived = false, Disabled = false, Fork = false, Visibility = RepositoryVisibility.Private } };
    private static async Task AssertCharges(ForgeTestFixture forge, int outstanding, long charge)
    {
        await using var db = forge.Identity.TenantDb(); var capacity = await db.CompletionCapacities.AsNoTracking().SingleAsync();
        Assert.Equal(outstanding, capacity.Outstanding); Assert.Equal(charge, capacity.ChargeBytes);
        Assert.Equal(outstanding, await db.IndexBuildAttempts.CountAsync(x => x.CompletionCapacityHeld));
        Assert.Equal(charge, await db.IndexBuildAttempts.SumAsync(x => x.StorageChargeBytes));
    }
    // Explicit expired database history, not elapsed full-duration lease qualification; Control settles it.
    private static Task ExpireAsync(EngineControlFixture control) => BuildLeaseRecords.ExpireAsync(control, TestContext.Current.CancellationToken);
    private static async Task AssertExpiredOnce(ForgeTestFixture forge)
    {
        await using var db = forge.Identity.TenantDb();
        Assert.Single(await db.AuditEvents.Where(x => x.Action == AuditActions.AttemptExpired.Name).ToArrayAsync());
    }

    // Observe the committed reservation during real fixture HTTPS minting. Assignment and receipt must carry one hold,
    // reduced limits must preserve it, and acceptance/replay must release the count exactly once.
    [Fact]
    public async Task Reservation_assignment_and_receipt_carry_one_capacity_hold()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register, observeSessions: true); await using var control = await Control(forge);
        var candidate = await BuildAsync(forge); var node = EngineControlFixture.Registration();
        await control.Client.RegisterNodeAsync(node, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        var observed = 0;
        forge.DuringProviderCall = async () => {
            await using var db = forge.Identity.TenantDb(); var attempt = await db.IndexBuildAttempts.SingleAsync();
            Assert.Equal(IndexAttemptState.Reserved, attempt.State); Assert.Null(attempt.AssignedAt); Assert.Equal(1, attempt.AttemptNumber);
            await AssertCharges(forge, 1, Budget); Interlocked.Increment(ref observed);
            await db.Database.ExecuteSqlRawAsync("UPDATE indexing.completion_capacity SET \"MaximumOutstanding\" = 1, \"BudgetBytes\" = 1");
        };
        var assignment = Assert.Single((await ClaimAsync(control, node, TestContext.Current.CancellationToken)).Assignments); Assert.True(observed > 0);
        await AssertCharges(forge, 1, Budget);
        await using (var db = forge.Identity.TenantDb()) {
            var attempt = await db.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken); Assert.NotNull(attempt.AssignedAt); Assert.Equal(IndexAttemptState.Running, attempt.State);
            Assert.Equal(candidate.BuildId, attempt.BuildId); Assert.Equal(1, attempt.AttemptNumber);
        }
        var files = control.Artifacts; files.Content = assignment.Content.Clone(); files.Prefix = assignment.OutputKeyPrefix;
        var input = new CompleteBuildRequest { CompletionId = EngineGuid.ToBytes(Guid.NewGuid()),
            Authority = new() { Node = node.Node, Build = assignment.Content.Build },
            Manifest = files.Manifest(files.Shards().Concat([files.Write(ArtifactKind.Dependencies)]), datasets: true) };
        var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        Assert.Equal(CompletionDecision.Received, (await client.CompleteBuildAsync(input, control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Decision);
        await AssertCharges(forge, 1, Budget); await control.ProcessCompletionsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(CompletionDecision.AlreadyAccepted, (await client.CompleteBuildAsync(input, control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Decision);
        await using var check = forge.Identity.TenantDb(); var bytes = await check.IndexArtifacts.SumAsync(x => x.SizeBytes, cancellationToken: TestContext.Current.CancellationToken);
        await AssertCharges(forge, 0, bytes);
        // Engine requests are the engine source with the node referenced; completion processing is a worker. Both are the system actor's,
        // with the build's repository and requester referenced and the build's commit in the detail.
        var lifecycle = await check.AuditEvents.Where(x => x.SubjectKey == candidate.BuildId.ToString("D") && x.Action.StartsWith("indexing.")
            && x.Action != AuditActions.BuildRequested.Name)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal([AuditActions.AttemptClaimed.Name, AuditActions.AttemptReserved.Name, AuditActions.BuildAccepted.Name, AuditActions.CompletionReceived.Name],
            lifecycle.Select(x => x.Action).Order());
        Assert.All(lifecycle, x => Assert.Equal((forge.Identity.SystemActor, x.Action == AuditActions.BuildAccepted.Name ? AuditSourceKind.Worker : AuditSourceKind.Engine,
            x.Action == AuditActions.BuildAccepted.Name ? "completion-recovery" : "", (AuditCredentialKind?)null), (x.ActorId, x.Source, x.SourceName, x.CredentialKind)));
        var ids = lifecycle.Select(x => x.AuditEventId).ToArray();
        var references = await check.AuditEventReferences.Where(x => ids.Contains(x.AuditEventId) && x.Role != AuditReferenceRole.Subject)
            .ToListAsync(TestContext.Current.CancellationToken);
        var repository = (AuditReferenceRole.Repository, candidate.RepositoryId.ToString(CultureInfo.InvariantCulture));
        Assert.All(lifecycle, x => Assert.Equal(x.Action == AuditActions.BuildAccepted.Name
                ? [repository, (AuditReferenceRole.Requester, forge.Identity.Actor.ToString("D"))]
                : new[] { repository, (AuditReferenceRole.Requester, forge.Identity.Actor.ToString("D")), (AuditReferenceRole.Node, node.Node.NodeId) },
            references.Where(r => r.AuditEventId == x.AuditEventId).OrderBy(r => r.Role).Select(r => (r.Role, r.Key))));
        Assert.All(references.Where(r => r.Role == AuditReferenceRole.Repository), r => Assert.Equal(forge.BuildRepository.FullName, r.Label));
        var commit = await check.IndexBuilds.Where(x => x.BuildId == candidate.BuildId).Select(x => x.PinnedCommit).SingleAsync(TestContext.Current.CancellationToken);
        Assert.All(lifecycle, x => Assert.Equal(commit, JsonDocument.Parse(x.Detail!).RootElement.GetProperty("commit").GetString()));
        Assert.All(forge.Observation.ConnectionsDuringProviderCall, x => Assert.Equal(0, x));
    }

    // Clone access issuance records the connection's health: a forge failure releases the reservation, a later success clears it.
    [Fact]
    public async Task Clone_access_outcome_is_recorded_as_connection_health()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); await using var control = await Control(forge);
        await BuildAsync(forge); var node = EngineControlFixture.Registration();
        await control.Client.RegisterNodeAsync(node, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        forge.ProviderStatus = 403;
        Assert.Empty((await ClaimAsync(control, node, TestContext.Current.CancellationToken)).Assignments);
        await using (var db = forge.Identity.TenantDb())
        {
            var connection = await db.ForgeConnections.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal(ForgeErrorCategory.InsufficientAccess, connection.LastErrorCategory); Assert.NotNull(connection.LastErrorAt);
            Assert.Single(await db.AuditEvents.Where(x => x.Action == "indexing.reservation.released").ToArrayAsync(TestContext.Current.CancellationToken));
        }
        await BuildLeaseRecords.DueAsync(control, TestContext.Current.CancellationToken);
        forge.ProviderStatus = 201;
        Assert.Single((await ClaimAsync(control, node, TestContext.Current.CancellationToken)).Assignments);
        await using var check = forge.Identity.TenantDb();
        var healthy = await check.ForgeConnections.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);
        Assert.Null(healthy.LastErrorCategory); Assert.Null(healthy.LastErrorAt); Assert.True(healthy.LastSucceededAt >= healthy.LastCheckedAt);
    }

    // While one Control has reserved a build and is minting, another must return empty without a forge call.
    // Cancelling the first RPC leaves only an unassigned reservation, which independent expiry recovery releases fully.
    [Fact]
    public async Task Competing_control_does_not_mint_and_cancelled_mint_recovers_unused_capacity()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register, observeSessions: true); var candidate = await BuildAsync(forge);
        await using var first = await Control(forge);
        await using var second = await EngineControlFixture.CreateAsync(TestOperations.Operations, identity: forge.Identity, configure: forge.ConfigureControl, files: forge.ControlFiles,
            runtime: forge.ControlRuntime, observed: forge.ControlObserved, artifactRoot: first.Artifacts.Root);
        var node = EngineControlFixture.Registration(); node.Indexer.Slots = 1; await first.Client.RegisterNodeAsync(node, first.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        forge.DuringProviderCall = async () => { entered.TrySetResult(); await release.Task.WaitAsync(TimeSpan.FromSeconds(15)); };
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var claiming = ClaimAsync(first, node, cancellation.Token);
        try {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken); var calls = forge.ProviderCalls;
            Assert.Empty((await ClaimAsync(second, node, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).Assignments); Assert.Equal(calls, forge.ProviderCalls);
            await AssertCharges(forge, 1, Budget);
            cancellation.Cancel(); var error = await Assert.ThrowsAsync<RpcException>(() => claiming); Assert.Equal(StatusCode.Cancelled, error.StatusCode);
        }
        finally { release.TrySetResult(); }
        await ExpireAsync(first);
        await AssertExpiredOnce(forge); await AssertCharges(forge, 0, 0);
        await using var check = forge.Identity.TenantDb(); Assert.Null((await check.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).AssignedAt);
        Assert.Equal(IndexBuildState.Pending, (await check.IndexBuilds.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.All(forge.Observation.ConnectionsDuringProviderCall, x => Assert.Equal(0, x));
    }

    // A locked candidate must be skipped at either parent level. The same request must assign the next repository,
    // leaving the locked build pending with no reservation or clone-token call for it.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Busy_repository_or_build_is_skipped_before_minting(bool lockBuild)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        forge.Pages[1] = new() { HasMore = false, Repositories = [ForgeTestFixture.Repository(42), ForgeTestFixture.Repository(43)] };
        forge.BuildRepositories.Add("42", ForgeTestFixture.Repository(42)); forge.BuildRepositories.Add("43", ForgeTestFixture.Repository(43));
        var rule = await forge.CreateRuleAsync();
        await forge.DiscoverAsync(rule);
        foreach (var repository in (await forge.Gateway(false).InvokeAsync(new ListRepositoriesRequest(), forge.Identity.Authority, TestContext.Current.CancellationToken)).Repositories)
            await forge.Gateway(false).InvokeAsync(new RequestIndexBuildRequest { RepositoryId = repository.RepositoryId, ExpectedConfigurationRevision = 1, IdempotencyKey = Guid.NewGuid() }, forge.Identity.Authority, TestContext.Current.CancellationToken);
        await using var control = await Control(forge); var node = EngineControlFixture.Registration(); await control.Client.RegisterNodeAsync(node, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        var candidates = await control.Destination.InvokeSystemAsync(new SelectBuildCandidates { Caller = EngineControlFixture.Caller(), Input = Claim(node) }, cancellationToken: TestContext.Current.CancellationToken); Assert.Equal(2, candidates.Length);
        await using var blocker = forge.Identity.TenantDb(); await using var transaction = await blocker.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
        if (lockBuild) await blocker.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM indexing.builds WHERE \"BuildId\" = {candidates[0].BuildId} FOR UPDATE", cancellationToken: TestContext.Current.CancellationToken);
        else await blocker.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM catalog.repositories WHERE \"RepositoryId\" = {candidates[0].RepositoryId} FOR UPDATE", cancellationToken: TestContext.Current.CancellationToken);
        forge.DuringProviderCall = async () => {
            await using var db = forge.Identity.TenantDb(); Assert.Equal(candidates[1].BuildId, (await db.IndexBuildAttempts.SingleAsync()).BuildId);
        };
        try {
            var assigned = Assert.Single((await ClaimAsync(control, node, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken)).Assignments);
            Assert.Equal(EngineGuid.ToBytes(candidates[1].BuildId), assigned.Content.Build.BuildId);
        }
        finally { await transaction.RollbackAsync(TestContext.Current.CancellationToken); }
        await using var check = forge.Identity.TenantDb();
        Assert.Equal(0, (await check.IndexBuilds.SingleAsync(x => x.BuildId == candidates[0].BuildId, cancellationToken: TestContext.Current.CancellationToken)).CurrentAttemptNumber);
        Assert.Single(await check.IndexBuildAttempts.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // Host clocks skewed in either direction must not affect registration, claim or recovery expiry. The skew is ten times the lease, and
    // within the validity of the test certificates, which Control checks on its own clock.
    // Database-time expiry alone fences renewal and selects an assigned attempt for recovery, retaining possible uploads.
    [Theory]
    [InlineData(-10)] [InlineData(10)]
    public async Task Host_clock_skew_cannot_grant_or_extend_attempt_authority(int minutes)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); var candidate = await BuildAsync(forge);
        await using var control = await Control(forge); control.Clock.Advance(TimeSpan.FromMinutes(minutes));
        // The node's certificate is valid on both clocks: Control checks it on its own clock, the handler fence on the database's.
        DateTimeOffset now = DateTimeOffset.UtcNow, skewed = control.Clock.GetUtcNow();
        control.Nodes.Use("dev-indexer", NodeRole.Indexer, control.Nodes.Issue("dev-indexer", NodeRole.Indexer,
            notBefore: (now < skewed ? now : skewed).AddMinutes(-1), notAfter: (now > skewed ? now : skewed).AddHours(12)));
        var node = EngineControlFixture.Registration(); await control.Client.RegisterNodeAsync(node, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        var assigned = Assert.Single((await ClaimAsync(control, node, TestContext.Current.CancellationToken)).Assignments);
        var lease = await BuildLeaseRecords.ReadAsync(control, candidate.BuildId, TestContext.Current.CancellationToken);
        await using (var system = forge.Identity.SystemDb()) {
            var worker = await system.EngineNodes.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.InRange(lease.ExpiresAt!.Value - lease.ReadAt, TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(60));
            Assert.InRange(lease.ReadAt - worker.LastHeartbeatAt, TimeSpan.Zero, TimeSpan.FromSeconds(15));
        }
        await ExpireAsync(control);
        var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        Assert.Equal(LeaseDecision.Fenced, (await client.RenewBuildLeaseAsync(new() { Authority = new() {
            Node = node.Node, Build = assigned.Content.Build } }, control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Decision);
        await AssertExpiredOnce(forge); await AssertCharges(forge, 0, Budget);
    }

    // A blocked transition crosses an explicitly shortened database lease, which Control settles meanwhile. Assignment/renewal must reject it
    // after the lock wait; a settlement waiting for capacity completes after it and credits only never-assigned bytes.
    [Theory]
    [InlineData("assign")] [InlineData("renew")] [InlineData("recover")]
    public async Task Post_lock_database_time_controls_every_attempt_transition(string transition)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register, observeSessions: true); var candidate = await BuildAsync(forge);
        await using var control = await Control(forge); var node = EngineControlFixture.Registration(); await control.Client.RegisterNodeAsync(node, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        var prepared = await control.Destination.InvokeSystemAsync(new ReserveBuildClaim { Caller = EngineControlFixture.Caller(), Candidate = candidate, Input = Claim(node) }, TestContext.Current.CancellationToken);
        Assert.NotNull(prepared);
        BuildAssignment? assigned = null;
        if (transition == "renew") assigned = await control.Destination.InvokeSystemAsync(new CommitBuildClaim { Caller = EngineControlFixture.Caller(), Input = Claim(node), Prepared = prepared, Access = Access(forge) }, TestContext.Current.CancellationToken);
        var reserved = await BuildLeaseRecords.ReadAsync(control, candidate.BuildId, TestContext.Current.CancellationToken);
        await BuildLeaseRecords.AgeAsync(control, candidate.BuildId, reserved.ExpiresAt!.Value - reserved.ReadAt - TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await using var blocker = forge.Identity.SystemDb(); await using var transaction = await blocker.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
        if (transition == "recover") await blocker.Database.ExecuteSqlRawAsync("SELECT 1 FROM indexing.completion_capacity FOR UPDATE", cancellationToken: TestContext.Current.CancellationToken);
        else await blocker.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"engine-node:" + node.Node.NodeId}, 0))", cancellationToken: TestContext.Current.CancellationToken);
        Task transitionTask;
        if (transition == "assign") transitionTask = Task.Run(async () => Assert.Null(await control.Destination.InvokeSystemAsync(new CommitBuildClaim { Caller = EngineControlFixture.Caller(), Input = Claim(node), Prepared = prepared, Access = Access(forge) })), TestContext.Current.CancellationToken);
        else if (transition == "recover") transitionTask = Eventual.UntilAsync(async () => {
            await using var db = forge.Identity.TenantDb();
            return (await db.IndexBuildAttempts.AsNoTracking().SingleAsync()).State == IndexAttemptState.Expired;
        }, "the settlement waiting for capacity", TimeSpan.FromSeconds(15));
        else transitionTask = Task.Run(async () => Assert.Equal(LeaseDecision.Fenced, (await new BuildCoordinator.BuildCoordinatorClient(control.Channel)
            .RenewBuildLeaseAsync(new() { Authority = new() { Node = node.Node, Build = assigned!.Content.Build } }, control.Headers())).Decision), TestContext.Current.CancellationToken);
        try {
            await Eventual.UntilAsync(async () => {
                var lease = await BuildLeaseRecords.ReadAsync(control, candidate.BuildId);
                return lease.ExpiresAt is not { } expires || expires <= lease.ReadAt;
            }, "shortened database lease expiry", TimeSpan.FromSeconds(6));
            // Settlement runs on Corfedo Work's connections; the other transitions on the product context's observed ones.
            await WaitForLockAsync(forge, transition == "recover" ? Corfedo.Runtime.Persistence.DatabasePools.WorkName : null);
        }
        finally { await transaction.RollbackAsync(TestContext.Current.CancellationToken); }
        await transitionTask.WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken);
        await BuildLeaseRecords.SettledAsync(forge.Identity); await AssertExpiredOnce(forge);
        Assert.Null(await control.Destination.InvokeSystemAsync(new CommitBuildClaim { Caller = EngineControlFixture.Caller(), Input = Claim(node), Prepared = prepared, Access = Access(forge) }, TestContext.Current.CancellationToken));
        Assert.False(await control.Destination.InvokeSystemAsync(new DeferBuildClaim { Prepared = prepared }, TestContext.Current.CancellationToken));
        await AssertCharges(forge, 0, transition == "renew" ? Budget : 0);
    }

    // PostgreSQL capacity contention must not shorten a new reservation using time read before the wait.
    // The committed lease starts after release of that lock, and its token still cannot renew before assignment.
    [Fact]
    public async Task Reservation_time_is_captured_after_capacity_contention_and_grants_no_worker_lease()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register, observeSessions: true); var candidate = await BuildAsync(forge);
        await using var control = await Control(forge); var node = EngineControlFixture.Registration(); await control.Client.RegisterNodeAsync(node, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        await using var blocker = forge.Identity.SystemDb(); await using var transaction = await blocker.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await blocker.Database.ExecuteSqlRawAsync("SELECT 1 FROM indexing.completion_capacity FOR UPDATE", cancellationToken: TestContext.Current.CancellationToken);
        var reserving = control.Destination.InvokeSystemAsync(new ReserveBuildClaim { Caller = EngineControlFixture.Caller(), Candidate = candidate, Input = Claim(node) }, TestContext.Current.CancellationToken).AsTask();
        DateTimeOffset released;
        try {
            await WaitForLockAsync(forge);
            released = await blocker.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        }
        finally { await transaction.RollbackAsync(TestContext.Current.CancellationToken); }
        var prepared = await reserving.WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken); Assert.NotNull(prepared);
        await using (var db = forge.Identity.TenantDb()) {
            var attempt = await db.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            var lease = await BuildLeaseRecords.ReadAsync(control, candidate.BuildId, TestContext.Current.CancellationToken);
            Assert.True(attempt.CreatedAt >= released); Assert.True(lease.ExpiresAt >= released + TimeSpan.FromSeconds(60));
        }
        var client = new BuildCoordinator.BuildCoordinatorClient(control.Channel);
        Assert.Equal(LeaseDecision.Fenced, (await client.RenewBuildLeaseAsync(new() { Authority = new() {
            Node = node.Node, Build = new() { BuildId = EngineGuid.ToBytes(candidate.BuildId), Attempt = (uint)prepared.AttemptNumber } } }, control.Headers(), cancellationToken: TestContext.Current.CancellationToken)).Decision);
        Assert.True(await control.Destination.InvokeSystemAsync(new DeferBuildClaim { Prepared = prepared }, TestContext.Current.CancellationToken));
        await AssertCharges(forge, 0, 0);
    }

    // Expire the reservation while the actual fixture provider is issuing clone access. Its late valid credentials
    // must never become an assignment, and the abandoned hold must be released exactly once.
    [Fact]
    public async Task Late_provider_reply_cannot_assign_an_expired_reservation()
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register, observeSessions: true); var candidate = await BuildAsync(forge);
        await using var control = await Control(forge); var node = EngineControlFixture.Registration(); await control.Client.RegisterNodeAsync(node, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        var observed = 0; forge.DuringProviderCall = async () => { if (Interlocked.Increment(ref observed) == 1) await ExpireAsync(control); };
        Assert.Empty((await ClaimAsync(control, node, TestContext.Current.CancellationToken)).Assignments); Assert.True(observed > 0);
        await using var db = forge.Identity.TenantDb(); var attempt = await db.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(IndexAttemptState.Expired, attempt.State); Assert.Null(attempt.AssignedAt);
        await AssertCharges(forge, 0, 0); await AssertExpiredOnce(forge);
        Assert.All(forge.Observation.ConnectionsDuringProviderCall, x => Assert.Equal(0, x));
    }

    // Pause after assignment eligibility reads but before its final SQL fence. Expired reservation authority,
    // stale worker liveness or insufficient credential lifetime must roll back assignment/audit and permit unused-byte release.
    [Theory]
    [InlineData("lease")] [InlineData("heartbeat")] [InlineData("credential")]
    public async Task Assignment_final_write_rechecks_expiry_after_preparation(string expiry)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); var candidate = await BuildAsync(forge);
        var gate = new AssignmentFenceGate();
        await using var control = await EngineControlFixture.CreateAsync(TestOperations.Operations, gate, forge.Identity, forge.ConfigureControl, forge.ControlRuntime, observed: forge.ControlObserved, files: forge.ControlFiles);
        var node = EngineControlFixture.Registration(); await control.Client.RegisterNodeAsync(node, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        var prepared = await control.Destination.InvokeSystemAsync(new ReserveBuildClaim { Caller = EngineControlFixture.Caller(), Candidate = candidate, Input = Claim(node) }, TestContext.Current.CancellationToken); Assert.NotNull(prepared);
        // The reservation's lease, shortened to the boundary for the lease case, and the other expiries are 2 seconds from the read.
        var reserved = await BuildLeaseRecords.ReadAsync(control, candidate.BuildId, TestContext.Current.CancellationToken);
        var boundary = reserved.ReadAt + TimeSpan.FromSeconds(2);
        if (expiry == "lease") await BuildLeaseRecords.AgeAsync(control, candidate.BuildId, reserved.ExpiresAt!.Value - boundary, TestContext.Current.CancellationToken);
        await using (var db = forge.Identity.SystemDb()) {
            if (expiry == "heartbeat") await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE serving.engine_nodes SET \"LastHeartbeatAt\" = {boundary.AddSeconds(-30)}", cancellationToken: TestContext.Current.CancellationToken);
        }
        var access = expiry == "credential" ? Access(forge) with { Credential = new() { Username = "fixture", Password = "fixture-clone-token", ExpiresAt = boundary.AddSeconds(30) } } : Access(forge);
        var commit = control.Destination.InvokeSystemAsync(new CommitBuildClaim { Caller = EngineControlFixture.Caller(), Input = Claim(node), Prepared = prepared, Access = access }, TestContext.Current.CancellationToken).AsTask();
        try {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await Eventual.UntilAsync(async () => {
                await using var db = forge.Identity.TenantDb();
                return await db.Database.SqlQuery<bool>($"SELECT clock_timestamp() >= {boundary} AS \"Value\"").SingleAsync();
            }, "assignment final-fence expiry", TimeSpan.FromSeconds(6));
        }
        finally { gate.Release.TrySetResult(); }
        Assert.Null(await commit.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        await using (var db = forge.Identity.TenantDb()) {
            Assert.Null((await db.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).AssignedAt);
            Assert.Empty(await db.AuditEvents.Where(x => x.Action == "indexing.attempt.claimed").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
        // An expired reservation lease is settled by Control, which expires the attempt and releases its capacity; otherwise the claim gives it back.
        if (expiry == "lease") await BuildLeaseRecords.SettledAsync(forge.Identity);
        Assert.Equal(expiry != "lease", await control.Destination.InvokeSystemAsync(new DeferBuildClaim { Prepared = prepared }, TestContext.Current.CancellationToken));
        await AssertCharges(forge, 0, 0);
    }

    // A stored secret has no expiry: the assignment carries it without one, so the worker bounds it by the build lease.
    // Access the engine would reject, or that could leak the secret through the URL, is never assigned.
    [Theory]
    [InlineData("lease-bounded")]
    [InlineData("userinfo")]
    [InlineData("control-username")]
    public async Task Assignment_carries_lease_bounded_credentials_and_rejects_unacceptable_access(string variant)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register); var candidate = await BuildAsync(forge);
        await using var control = await Control(forge);
        var node = EngineControlFixture.Registration(); await control.Client.RegisterNodeAsync(node, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        var prepared = await control.Destination.InvokeSystemAsync(new ReserveBuildClaim { Caller = EngineControlFixture.Caller(), Candidate = candidate, Input = Claim(node) }, TestContext.Current.CancellationToken); Assert.NotNull(prepared);
        var access = Access(forge) with { Credential = new() { Username = variant == "control-username" ? "account\nhost=evil" : "account@example.com", Password = "fixture-stored-token" } };
        if (variant == "userinfo") access = access with { Repository = access.Repository with { CloneUrl = access.Repository.CloneUrl.Replace("https://", "https://account@") } };
        var assignment = await control.Destination.InvokeSystemAsync(new CommitBuildClaim { Caller = EngineControlFixture.Caller(), Input = Claim(node), Prepared = prepared, Access = access }, TestContext.Current.CancellationToken);
        if (variant != "lease-bounded") { Assert.Null(assignment); return; }
        Assert.NotNull(assignment);
        Assert.Equal("account@example.com", assignment.CloneConfiguration.Credential.HttpBasic.Username);
        Assert.Equal("fixture-stored-token", assignment.CloneConfiguration.Credential.HttpBasic.Password);
        Assert.Null(assignment.CloneConfiguration.Credential.ExpiresAt);
        Assert.DoesNotContain("account", assignment.CloneConfiguration.Url);
    }

    private sealed class AssignmentFenceGate : DbCommandInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData data,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE indexing.build_attempts SET \"State\" = \"State\"", StringComparison.Ordinal)) {
                Entered.TrySetResult(); await Release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            return result;
        }
    }

    // Kill a real Control process after reservation, after assignment SQL but before commit, or after assignment commit.
    // Recovery must preserve the grant distinction: unused reservations release their charge; a lost assignment reply keeps it.
    [Theory]
    [InlineData("reserved", 78)] [InlineData("assignment-save", 79)] [InlineData("assigned", 80)]
    public async Task Control_process_exit_recovers_the_exact_reservation_or_assignment_boundary(string boundary, int exit)
    {
        await using var forge = await ForgeTestFixture.CreateAsync(TestOperations.Register, observeSessions: true); var candidate = await BuildAsync(forge);
        await using var control = await Control(forge); var node = EngineControlFixture.Registration(); await control.Client.RegisterNodeAsync(node, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        var calls = forge.ProviderCalls;
        var result = await TestProcess.RunAsync("dotnet", [typeof(BuildReservationTests).Assembly.Location, "crash-build-reservation", boundary],
            new Dictionary<string, string> { ["CORFEDO_CRASH_TEST_POSTGRES"] = forge.Observation.ConnectionString },
            JsonSerializer.Serialize(new ReservationCrashInput { Claim = Convert.ToBase64String(Claim(node).ToByteArray()),
                Forge = forge.ProcessConfiguration, Storage = control.Artifacts.Settings }), TimeSpan.FromSeconds(30));
        Assert.True(result.ExitCode == exit, result.Output);
        if (boundary == "reserved") Assert.Equal(calls, forge.ProviderCalls); else Assert.True(forge.ProviderCalls > calls);
        await AssertCharges(forge, 1, Budget);
        await using (var db = forge.Identity.TenantDb()) {
            var attempt = await db.IndexBuildAttempts.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(boundary == "assigned" ? IndexAttemptState.Running : IndexAttemptState.Reserved, attempt.State);
            Assert.Equal(boundary == "assigned", attempt.AssignedAt is not null);
            Assert.Equal(boundary == "assigned" ? 1 : 0, await db.AuditEvents.CountAsync(x => x.Action == "indexing.attempt.claimed", cancellationToken: TestContext.Current.CancellationToken));
        }
        await ExpireAsync(control);
        await AssertExpiredOnce(forge); await AssertCharges(forge, 0, boundary == "assigned" ? Budget : 0);
        await control.Client.HeartbeatAsync(new() { Node = node.Node, Sequence = 1 }, control.Headers(), cancellationToken: TestContext.Current.CancellationToken);
        var next = Assert.Single((await ClaimAsync(control, node, TestContext.Current.CancellationToken)).Assignments); Assert.Equal(2U, next.Content.Build.Attempt);
        Assert.All(forge.Observation.ConnectionsDuringProviderCall, x => Assert.Equal(0, x));
    }

    private static Task WaitForLockAsync(ForgeTestFixture forge, string? pool = null) => Eventual.UntilAsync(async () => {
        await using var db = forge.Identity.SystemDb(); var name = pool ?? new NpgsqlConnectionStringBuilder(forge.Observation.ConnectionString).ApplicationName;
        return await db.Database.SqlQuery<bool>($"SELECT EXISTS(SELECT 1 FROM pg_stat_activity WHERE datname = current_database() AND application_name = {name} AND wait_event_type = 'Lock') AS \"Value\"").SingleAsync();
    }, "Control database lock wait", TimeSpan.FromSeconds(5));
}
