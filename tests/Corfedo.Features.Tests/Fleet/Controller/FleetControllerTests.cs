using System.Collections.Concurrent;
using Corfedo.Features.Fleet.Nodes;
using Corfedo.Features.Fleet.Publication;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Fleet.Health;
using Corfedo.Features.Fleet.Reconciliation;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Corfedo.Contracts.Indexing;
using Corfedo.Features.Engine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Corfedo.Features.Tests.Fleet.Controller;

[Trait("Category", "Integration")]
public sealed class FleetControllerTests
{
    [Fact]
    public async Task Control_observes_an_empty_fleet_with_no_nodes_no_streams_and_no_redis()
    {
        await using var control = await EngineControlFixture.CreateAsync(TestOperations.Operations, fleet: true);
        await using var db = control.Identity.SystemDb();
        await Eventual.UntilAsync(async () => await db.FleetObservations.AsNoTracking().AnyAsync(), "the first node health sweep with an empty fleet");
        Assert.Empty(await db.EngineNodes.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Requested_but_unaccepted_build_remains_pending_without_synthetic_placement()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register, hosted: true);
        await f.Forge.Gateway(false).InvokeAsync(new RequestIndexBuildRequest { RepositoryId = f.RepositoryId, ExpectedConfigurationRevision = 1,
            IdempotencyKey = Guid.NewGuid() }, f.Forge.Identity.Authority, TestContext.Current.CancellationToken);
        await Eventual.UntilAsync(async () =>
        {
            await using var db = f.Forge.Identity.TenantDb();
            return await db.RepositoryReconciliations.AnyAsync(x => x.Outcome == ReconciliationOutcome.Pending && x.EvaluatedPolicyRevision > 0);
        }, "pending accepted-input demand with no worker activity");
        await using var check = f.Forge.Identity.TenantDb();
        Assert.Empty(await check.RepositoryPublications.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken)); Assert.Empty(await check.DesiredPlacements.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Reconciliation_unloads_desired_state_left_without_a_publication()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); var snapshot = await f.SnapshotAsync(node);
        await using (var db = f.Forge.Identity.TenantDb())
        {
            db.RepositoryPublications.RemoveRange(await db.RepositoryPublications.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        Assert.True(await f.ReconcileAsync(build));
        var empty = await f.SnapshotAsync(node); Assert.Empty(empty.Search); Assert.True(empty.SnapshotRevision > snapshot.SnapshotRevision);
    }

    // A watch holding the current revision skips the payload read; node fencing still applies to an unchanged revision.
    [Fact]
    public async Task Assignment_read_skips_an_unchanged_revision_after_fencing()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); var snapshot = await f.SnapshotAsync(node);
        Assert.NotEmpty(snapshot.Search);
        Task<AssignmentSnapshot?> Read(NodeIdentity identity, ulong known) => f.Control.Destination.InvokeSystemAsync(new ReadEngineAssignments
            { Caller = EngineControlFixture.Caller(identity, NodeRole.Search), Node = identity, KnownRevision = known }, cancellationToken: TestContext.Current.CancellationToken).AsTask();
        Assert.Null(await Read(node.Node, snapshot.SnapshotRevision));
        Assert.Equal(snapshot, await Read(node.Node, snapshot.SnapshotRevision - 1));
        var fenced = node.Node.Clone(); fenced.Incarnation = EngineGuid.ToBytes(Guid.NewGuid());
        var failure = await Assert.ThrowsAsync<Corfedo.Contracts.Execution.OperationFailure>(() => Read(fenced, snapshot.SnapshotRevision));
        Assert.Equal(Corfedo.Contracts.Execution.FailureCode.Conflict, failure.Code);
    }

    [Fact]
    public async Task Expired_owner_cannot_renew_assign_publish_or_complete_after_takeover()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var leases = f.Control.Services.GetRequiredService<LeaseOperations>();
        var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        var (oldLease, old) = Assert.NotNull(await f.ClaimLeaseAsync(build));
        Assert.Null(await f.ClaimLeaseAsync(build, request: false, owner: OwnerId.New()));
        await f.ExpireLeasesAsync();
        Assert.False((await leases.RenewAsync(oldLease, TestContext.Current.CancellationToken)).Valid);
        // Reacquisition by the same owner must still allocate a new epoch.
        var (currentLease, current) = Assert.NotNull(await f.ClaimLeaseAsync(build, request: false));
        Assert.True(currentLease.Epoch > oldLease.Epoch);
        await Assert.ThrowsAsync<LeaseLostException>(() => f.Control.Destination.InvokeSystemAsync(new ReconcileRepositoryPlacements { Run = old }, TestContext.Current.CancellationToken).AsTask());
        Assert.Empty((await f.SnapshotAsync(node)).Search);
        Assert.True(await f.Control.Destination.InvokeSystemAsync(new ReconcileRepositoryPlacements { Run = current }, TestContext.Current.CancellationToken));
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        await Assert.ThrowsAsync<LeaseLostException>(() => f.Control.Destination.InvokeSystemAsync(new PublishRepositoryBuild { Run = old }, TestContext.Current.CancellationToken).AsTask());
        await Assert.ThrowsAsync<LeaseLostException>(() => f.CompleteAsync(old, failed: true));
        // The readiness change requested a follow-up run while the current run holds the record: the current run publishes, and its
        // result makes the follow-up due.
        Assert.True(await f.Control.Destination.InvokeSystemAsync(new PublishRepositoryBuild { Run = current }, TestContext.Current.CancellationToken));
        await f.CompleteAsync(current);
        var (nextLease, next) = Assert.NotNull(await f.ClaimLeaseAsync(build, request: false)); Assert.True(nextLease.Epoch > currentLease.Epoch);
        Assert.False(await f.Control.Destination.InvokeSystemAsync(new PublishRepositoryBuild { Run = next }, TestContext.Current.CancellationToken));
        await f.CompleteAsync(next);
        await f.Control.RestartAsync();
        var (restarted, _) = Assert.NotNull(await f.ClaimLeaseAsync(build)); Assert.True(restarted.Epoch > nextLease.Epoch);
        await using var check = f.Forge.Identity.TenantDb();
        var state = await check.RepositoryReconciliations.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ReconciliationOutcome.Converged, state.Outcome); Assert.Null(state.LastError); Assert.Equal(0, (await f.RepositoryRecordAsync(build.RepositoryId)).Lease.Failures);
        Assert.Single(await check.AuditEvents.Where(x => x.Action == "serving.build.published").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // A request that arrives while a run holds the record does not fence the run: its result, even a failure, leaves exactly one
    // follow-up run of the newer revision, due after the source's failure backoff (none for the sources these tests claim from).
    [Fact]
    public async Task Request_during_a_run_is_served_by_one_follow_up_run_after_its_result()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        var (oldLease, old) = Assert.NotNull(await f.ClaimLeaseAsync(build));
        var claimed = (await f.RepositoryRecordAsync(build.RepositoryId)).ClaimedRevision;
        Assert.True(await f.Control.Destination.InvokeSystemAsync(new WakeFleetRepository { TenantId = f.Tenant, RepositoryId = build.RepositoryId }, TestContext.Current.CancellationToken));
        Assert.Null(await f.ClaimLeaseAsync(build, request: false, owner: OwnerId.New()));
        Assert.True(await f.Control.Destination.InvokeSystemAsync(new ReconcileRepositoryPlacements { Run = old }, TestContext.Current.CancellationToken));
        Assert.NotEmpty((await f.SnapshotAsync(node)).Search);
        await f.CompleteAsync(old, failed: true);
        var failed = await f.RepositoryRecordAsync(build.RepositoryId);
        Assert.Equal(1, failed.Lease.Failures); Assert.True(failed.RequestedRevision > claimed); Assert.Null(failed.Lease.ExpiresAt);
        await using (var db = f.Forge.Identity.TenantDb())
        {
            var state = await db.RepositoryReconciliations.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(ReconciliationOutcome.Failed, state.Outcome); Assert.Equal(CompleteRepositoryReconciliationHandler.FailureCode, state.LastError);
        }
        var (nextLease, _) = Assert.NotNull(await f.ClaimLeaseAsync(build, request: false));
        Assert.True(nextLease.Epoch > oldLease.Epoch);
        Assert.Equal(failed.RequestedRevision, (await f.RepositoryRecordAsync(build.RepositoryId)).ClaimedRevision);
    }

    // Hosted Control must recover durable demand without watches or hints. Controlled nodes report each current full snapshot;
    // once all input revisions have been evaluated, a restart must preserve the unchanged assignment payload.
    [Fact]
    public async Task Hosted_control_records_demand_and_recovers_without_assignment_watches_or_notification_consumers()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register, hosted: true, consumeFleet: false); var build = await f.AcceptAsync();
        await Eventual.UntilAsync(async () =>
        {
            await using var db = f.Forge.Identity.TenantDb();
            return await db.RepositoryReconciliations.AnyAsync(x => x.Outcome == ReconciliationOutcome.WaitingForCapacity && x.EvaluatedPolicyRevision > 0);
        }, "durable waiting outcome with no search nodes");
        await f.Control.RestartAsync(); var node = await f.RegisterSearchAsync();
        await Eventual.UntilAsync(async () => (await f.SnapshotAsync(node)).Search.Count == 2, "autonomous assignment without WatchAssignments");
        await Eventual.UntilAsync(async () =>
        {
            await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
            await using var db = f.Forge.Identity.TenantDb();
            return await db.RepositoryPublications.AnyAsync(x => x.ServingBuildId == build.TargetBuildId);
        }, "autonomous exact-ready publication");
        var snapshot = await f.SnapshotAsync(node);
        await f.Control.RestartAsync();
        Assert.Equal(snapshot, await f.SnapshotAsync(node));
    }

    [Fact]
    public async Task Readiness_expires_unless_a_heartbeat_attests_the_current_report()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); var generation = await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        Assert.NotEqual(0UL, generation);
        await f.ExpireReadinessAsync(node);
        Assert.False(await f.PublishAsync(build));
        // A heartbeat without the generation, or with another one, keeps the node alive but does not renew readiness.
        await f.HeartbeatAsync(node, 1, 0); Assert.False(await f.PublishAsync(build));
        await f.HeartbeatAsync(node, 2, generation + 1); Assert.False(await f.PublishAsync(build));
        await f.HeartbeatAsync(node, 3, generation); Assert.True(await f.PublishAsync(build));
        // A repeated sequence renews nothing.
        await f.ExpireReadinessAsync(node);
        await f.HeartbeatAsync(node, 3, generation);
        await using var db = f.Forge.Identity.SystemDb();
        Assert.True((await db.NodeManifests.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.NodeId == node.Node.NodeId, TestContext.Current.CancellationToken))
            .LastReadinessAt < DateTimeOffset.UtcNow.AddSeconds(-30));
    }

    [Fact]
    public async Task Healthy_serving_placement_survives_grace_and_missing_node_recovers_the_same_build()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var first = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(first))); await f.PublishAsync(build);
        var replacement = await f.RegisterSearchAsync("dev-search-2");
        await using (var db = f.Forge.Identity.SystemDb())
            await db.EngineNodes.Where(x => x.NodeId == first.Node.NodeId).ExecuteUpdateAsync(update => update.SetProperty(x => x.LastHeartbeatAt, DateTimeOffset.UtcNow.AddSeconds(-31)), cancellationToken: TestContext.Current.CancellationToken);
        await f.Control.Destination.InvokeSystemAsync(new AssessNodeHealth { NodeId = first.Node.NodeId }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(await f.ReconcileAsync(build)); Assert.Empty((await f.SnapshotAsync(replacement)).Search);
        await using (var db = f.Forge.Identity.SystemDb())
        {
            Assert.Equal(EngineNodeHealth.Stale, (await db.EngineNodes.SingleAsync(x => x.NodeId == first.Node.NodeId, cancellationToken: TestContext.Current.CancellationToken)).Health);
            await db.EngineNodes.Where(x => x.NodeId == first.Node.NodeId).ExecuteUpdateAsync(update => update.SetProperty(x => x.LastHeartbeatAt, DateTimeOffset.UtcNow.AddSeconds(-61)), cancellationToken: TestContext.Current.CancellationToken);
        }
        await f.Control.Destination.InvokeSystemAsync(new AssessNodeHealth { NodeId = first.Node.NodeId }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(await f.ReconcileAsync(build)); Assert.Empty((await f.SnapshotAsync(first)).Search);
        Assert.All((await f.SnapshotAsync(replacement)).Search, p => Assert.Equal(EngineGuid.ToBytes(build.TargetBuildId), p.Artifact.Content.Build.BuildId));
        await using var check = f.Forge.Identity.TenantDb(); Assert.Equal(build.TargetBuildId, (await check.RepositoryPublications.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).ServingBuildId);
        Assert.Equal(ReconciliationOutcome.Unavailable, (await check.RepositoryReconciliations.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Outcome);
    }

    [Fact]
    public async Task Hosted_resource_failure_does_not_starve_offline_deletion_or_lose_retry_work()
    {
        long failingRepository = 0;
        var fault = new RollbackAfterSave((_, _) => Task.CompletedTask,
            db => db.Repositories.Local.Any(x => x.RepositoryId == failingRepository));
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register, fault, hosted: true);
        var build = await f.AcceptAsync(); failingRepository = build.RepositoryId;
        var other = await CatalogTestData.AddRepositoryAsync(f.Forge.Identity, external: "offline-deletion");
        await using (var db = f.Forge.Identity.TenantDb())
        {
            var repository = await db.Repositories.SingleAsync(x => x.RepositoryId == other, cancellationToken: TestContext.Current.CancellationToken); repository.Lifecycle = RepositoryLifecycle.Deleting;
            db.RepositoryCleanupIntents.Add(new() { TenantId = f.Tenant, RepositoryId = other, FenceRevision = 1, RequestedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        // The deletion's consumer wakes the repository's reconciliation.
        Assert.True(await f.Control.Destination.InvokeSystemAsync(new WakeFleetRepository { TenantId = f.Tenant, RepositoryId = other }, TestContext.Current.CancellationToken));
        await Eventual.UntilAsync(async () =>
        {
            await using var db = f.Forge.Identity.TenantDb();
            return (await f.RepositoryRecordAsync(build.RepositoryId)).Lease.Failures > 0
                && await db.RepositoryReconciliations.AnyAsync(x => x.RepositoryId == other && x.Outcome == ReconciliationOutcome.Deleted)
                && (await f.RepositoryRecordAsync(other)).ConvergedRevision > 0;
        }, "independent deletion and durable failed-resource retry");
        Assert.True(fault.Observed);
        // A converged record runs again after the resync interval without a request.
        Assert.NotNull((await f.RepositoryRecordAsync(other)).Lease.DueAt);
    }

    // Two active Control hosts share PostgreSQL authority; after one stops, current full reports through the survivor must publish once.
    [Fact]
    public async Task Two_hosted_control_replicas_converge_and_survivor_publishes_without_engine_affinity()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register, hosted: true);
        await using var second = await EngineControlFixture.CreateAsync(TestOperations.Operations, identity: f.Forge.Identity, configure: f.Forge.ConfigureControl, files: f.Forge.ControlFiles,
            connection: f.Forge.ObservedConnectionString, fleet: true);
        var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        AssignmentSnapshot? snapshot = null;
        await Eventual.UntilAsync(async () =>
        {
            snapshot = (await second.Destination.InvokeSystemAsync(new ReadEngineAssignments { Caller = EngineControlFixture.Caller(node.Node, NodeRole.Search), Node = node.Node }))!;
            return snapshot.Search.Count == 2;
        }, "assignment through two active Control replicas");
        Assert.Equal(snapshot, await f.SnapshotAsync(node));
        await f.Control.StopAsync();
        var client = new EngineFleet.EngineFleetClient(second.Channel);
        Assert.True((await client.ReportReadinessAsync(ServingFixture.Ready(snapshot!), second.Headers(NodeRole.Search), cancellationToken: TestContext.Current.CancellationToken)).IncarnationAccepted);
        await Eventual.UntilAsync(async () =>
        {
            var current = (await second.Destination.InvokeSystemAsync(new ReadEngineAssignments { Caller = EngineControlFixture.Caller(node.Node, NodeRole.Search), Node = node.Node }))!;
            Assert.True((await client.ReportReadinessAsync(ServingFixture.Ready(current), second.Headers(NodeRole.Search))).IncarnationAccepted);
            await using var db = f.Forge.Identity.TenantDb();
            return await db.RepositoryPublications.AnyAsync(x => x.ServingBuildId == build.TargetBuildId);
        }, "surviving Control publication");
        await using var check = f.Forge.Identity.TenantDb();
        Assert.Single(await check.AuditEvents.Where(x => x.Action == "serving.build.published").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // The health monitor's first sweep runs once the host has started, so Corfedo Work accepts the node change job it requests.
    [Fact]
    public async Task A_health_change_found_by_the_first_sweep_after_a_start_is_published()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync();
        await using (var db = f.Forge.Identity.SystemDb())
            await db.EngineNodes.Where(x => x.NodeId == node.Node.NodeId).ExecuteUpdateAsync(update => update.SetProperty(x => x.LastHeartbeatAt,
                DateTimeOffset.UtcNow.AddSeconds(-31)), cancellationToken: TestContext.Current.CancellationToken);
        var errors = new ErrorLog();
        await using var control = await EngineControlFixture.CreateAsync(TestOperations.Operations, identity: f.Forge.Identity, files: f.Forge.ControlFiles,
            configure: builder =>
            {
                f.Forge.ConfigureControl(builder);
                builder.Logging.AddProvider(errors);
            }, fleet: true);
        await Eventual.UntilAsync(async () =>
        {
            await using var db = f.Forge.Identity.SystemDb();
            return await db.EngineNodes.AnyAsync(x => x.NodeId == node.Node.NodeId && x.Health == EngineNodeHealth.Stale);
        }, "stale node after the first health sweep", TimeSpan.FromSeconds(30));
        Assert.Empty(errors.Of(typeof(NodeHealthSweep).FullName!));
    }

    private sealed class ErrorLog : ILoggerProvider
    {
        private readonly ConcurrentQueue<(string Category, string Message)> _entries = new();

        public IEnumerable<string> Of(string category) => _entries.Where(entry => entry.Category == category).Select(entry => entry.Message);
        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);
        public void Dispose() { }

        private sealed class Logger(ErrorLog log, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel)) log._entries.Enqueue((category, formatter(state, exception) + " " + exception?.GetType().Name));
            }
        }
    }

    // An open watch cannot renew node health. After exact initial publication, stale and missing heartbeat authority must drive
    // grace-period preservation followed by reassignment of the same published build, even while the original stream remains open. The
    // health sweep runs every 5 s, so the hosted waits allow several sweeps.
    [Fact]
    public async Task Open_assignment_watch_does_not_prevent_time_driven_loss_and_reassignment()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register, hosted: true, consumeFleet: false);
        var first = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await Eventual.UntilAsync(async () => (await f.SnapshotAsync(first)).Search.Count == 2, "initial assignment");
        await Eventual.UntilAsync(async () =>
        {
            await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(first)));
            await using var db = f.Forge.Identity.TenantDb(); return await db.RepositoryPublications.AnyAsync(x => x.ServingBuildId == build.TargetBuildId);
        }, "initial publication");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        using var watch = f.Client.WatchAssignments(new() { Node = first.Node }, f.Headers(first.Node.NodeId), cancellationToken: timeout.Token);
        Assert.True(await watch.ResponseStream.MoveNext(timeout.Token));
        var second = await f.RegisterSearchAsync("dev-search-2");
        await using (var db = f.Forge.Identity.SystemDb())
            await db.EngineNodes.Where(x => x.NodeId == first.Node.NodeId).ExecuteUpdateAsync(update => update.SetProperty(x => x.LastHeartbeatAt, DateTimeOffset.UtcNow.AddSeconds(-31)), cancellationToken: TestContext.Current.CancellationToken);
        await Eventual.UntilAsync(async () =>
        {
            await using var db = f.Forge.Identity.SystemDb();
            return await db.EngineNodes.AnyAsync(x => x.NodeId == first.Node.NodeId && x.Health == EngineNodeHealth.Stale);
        }, "hosted stale detection while watch stays open", TimeSpan.FromSeconds(30));
        Assert.Empty((await f.SnapshotAsync(second)).Search); Assert.Equal(2, (await f.SnapshotAsync(first)).Search.Count);
        await using (var db = f.Forge.Identity.SystemDb())
            await db.EngineNodes.Where(x => x.NodeId == first.Node.NodeId).ExecuteUpdateAsync(update => update.SetProperty(x => x.LastHeartbeatAt, DateTimeOffset.UtcNow.AddSeconds(-61)), cancellationToken: TestContext.Current.CancellationToken);
        await Eventual.UntilAsync(async () => (await f.SnapshotAsync(second)).Search.Count == 2, "hosted recovery after missing-node grace",
            TimeSpan.FromSeconds(30));
        Assert.Empty((await f.SnapshotAsync(first)).Search);
        await using var check = f.Forge.Identity.TenantDb();
        Assert.Equal(build.TargetBuildId, (await check.RepositoryPublications.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).ServingBuildId);
    }

    // A node holds artifact sizes within its disk, declared resident bytes and the shard load envelope within its managed memory, and at
    // most the assignments it registered.
    [Theory]
    [InlineData("disk")] [InlineData("memory")] [InlineData("assignments")]
    public async Task Concurrent_repository_claims_reserve_complete_builds_without_overcommitting_one_node(string limit)
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var first = await f.AcceptAsync();
        f.Forge.Pages[1] = new() { Repositories = [ForgeTestFixture.Repository(42), ForgeTestFixture.Repository(43)], HasMore = false };
        await using (var db = f.Forge.Identity.TenantDb())
        {
            var rule = await db.DiscoveryRules.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            await f.Forge.DiscoverAsync(rule);
        }
        long other;
        await using (var db = f.Forge.Identity.TenantDb()) other = (await db.Repositories.SingleAsync(x => x.ExternalRepositoryId == "43", cancellationToken: TestContext.Current.CancellationToken)).RepositoryId;
        f.Forge.BuildRepository = ForgeTestFixture.Repository(43); var second = await f.AcceptAsync(other);
        (long Bytes, long Resident, int Shards, long PartitionBytes, long PartitionResident)[] builds;
        await using (var db = f.Forge.Identity.TenantDb())
            builds = (await db.IndexArtifacts.Where(x => x.Kind == IndexArtifactKind.Shard).GroupBy(x => x.BuildId)
                .Select(x => new { Bytes = x.Sum(a => a.SizeBytes), Resident = x.Sum(a => a.ResidentBytes), Shards = x.Count(),
                    PartitionBytes = x.Where(a => a.Ordinal == 0).Max(a => a.SizeBytes), PartitionResident = x.Where(a => a.Ordinal == 0).Max(a => a.ResidentBytes) })
                .ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken))
                .Select(x => (x.Bytes, x.Resident, x.Shards, x.PartitionBytes, x.PartitionResident)).ToArray();
        var bytes = (ulong)builds.Max(x => x.Bytes); var shards = (uint)builds.Max(x => x.Shards);
        // One build's shards, the tenant's base slack and its module index rebuild.
        var memory = (ulong)(builds.Max(x => x.Resident) + Corfedo.Engine.Protocol.V1.EngineLimits.ModuleIndexBaseBytes
            + NodeCapacity.RebuildBytes(new() { SizeBytes = builds.Max(x => x.PartitionBytes), ResidentBytes = builds.Max(x => x.PartitionResident) }));
        await (limit switch
        {
            "disk" => f.RegisterSearchAsync(diskBytes: bytes),
            "memory" => f.RegisterSearchAsync(memoryBytes: memory),
            _ => f.RegisterSearchAsync(assignments: shards),
        });
        FleetRepositoryRun[] claims = [Assert.IsType<FleetRepositoryRun>(await f.ClaimAsync(first)), Assert.IsType<FleetRepositoryRun>(await f.ClaimAsync(second))];
        var changed = await Task.WhenAll(claims.Select(c => f.Control.Destination.InvokeSystemAsync(new ReconcileRepositoryPlacements { Run = c }).AsTask()));
        Assert.Single(changed, x => x);
        await using var check = f.Forge.Identity.TenantDb(); var placements = await check.DesiredPlacements.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2, placements.Length); Assert.Single(placements.Select(x => x.BuildId).Distinct());
        Assert.Contains(placements[0].BuildId, new[] { first.TargetBuildId, second.TargetBuildId });
        Assert.Equal(new[] { 0, 1 }, placements.OrderBy(x => x.Ordinal).Select(x => x.Ordinal));
    }

    // A node change wakes the node's placements and all capacity demand in bounded pages, with a fixed number of database commands per page.
    [Fact]
    public async Task Node_change_wakes_placed_and_waiting_work_with_a_fixed_number_of_commands_per_page()
    {
        var capture = new DatabaseCommandCapture();
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register, interceptor: capture); var node = await f.RegisterSearchAsync();
        var build = await f.AcceptAsync(); await f.ReconcileAsync(build);
        const int waiting = 500;
        var ct = TestContext.Current.CancellationToken;
        await using (var db = f.Forge.Identity.SystemDb())
        {
            var template = await db.Repositories.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.RepositoryId == build.RepositoryId, ct);
            Repository Copy(int i) => new() { TenantId = f.Tenant, Provider = template.Provider, ForgeOrigin = template.ForgeOrigin,
                ExternalRepositoryId = $"wake-{i}", CurrentName = $"wake/{i}", CloneUrl = template.CloneUrl };
            var repositories = Enumerable.Range(0, waiting + 1).Select(Copy).ToArray();
            db.Repositories.AddRange(repositories);
            await db.SaveChangesAsync(ct);
            // The last repository has converged work, which a node change leaves alone. No added record is due.
            db.RepositoryReconciliations.AddRange(repositories.Select((x, i) => new RepositoryReconciliation { TenantId = x.TenantId, RepositoryId = x.RepositoryId,
                Outcome = i < waiting ? ReconciliationOutcome.WaitingForCapacity : ReconciliationOutcome.Converged }));
            await db.SaveChangesAsync(ct);
        }
        // The fixture's records converged and run again after the safety sweep; postponed by an hour, only the wake makes them due within the
        // half hour the checks below allow.
        await f.Control.AgeAsync(f.Control.RepositorySource, new() { TenantId = f.Tenant, RepositoryId = build.RepositoryId }, TimeSpan.FromHours(-1));
        var repositoryKeys = await RepositoryKeysAsync(f, ct);
        var reconciles = f.Control.Services.GetRequiredService<ReconcileOperations>();
        var repositoryRevisions = (await reconciles.ReadManyAsync(f.Control.RepositorySource, repositoryKeys, ct)).ToDictionary(x => x.Key.RepositoryId, x => x.Value.RequestedRevision);

        capture.Reset();
        await Corfedo.Features.Fleet.NodeChanges.NodeChangeExecutor.WakeNodeWorkAsync(node.Node.NodeId, f.Control.Destination, ct);
        var commands = capture.Commands.Count;

        var work = (await reconciles.ReadManyAsync(f.Control.RepositorySource, repositoryKeys, ct)).Select(x => new { x.Key.RepositoryId,
            Requested = x.Value.RequestedRevision, Due = x.Value.Lease.DueAt, Soon = x.Value.Lease.ReadAt.AddMinutes(30) }).ToArray();
        Assert.Equal(waiting + 2, work.Length);
        var woken = work.Where(x => x.Requested == repositoryRevisions[x.RepositoryId] + 1 && x.Due < x.Soon).ToArray();
        Assert.Equal(waiting + 1, woken.Length); Assert.Contains(woken, x => x.RepositoryId == build.RepositoryId);
        Assert.Single(work, x => x.Requested == repositoryRevisions[x.RepositoryId]);
        // Pages of 100: five full pages and one with the last row. Each page is one transaction with a fixed number of the platform's
        // commands, whatever the page size; Corfedo Work's bulk request runs on the transaction's connection as one batch, outside the
        // context's command interceptor.
        var pages = (waiting + 1) / 100 + 1;
        Assert.Equal(pages * WakePageCommands, commands);
        Assert.Equal(pages, capture.TransactionStarts);
    }

    private static async Task<FleetRepositoryKey[]> RepositoryKeysAsync(ServingFixture f, CancellationToken ct)
    {
        await using var db = f.Forge.Identity.SystemDb();
        return await db.RepositoryReconciliations.IgnoreQueryFilters().Select(x => new FleetRepositoryKey { TenantId = x.TenantId, RepositoryId = x.RepositoryId })
            .ToArrayAsync(ct);
    }

    // The platform's commands of one wake page: the page with the records to request, and the missing records' insert.
    private const int WakePageCommands = 2;
}
