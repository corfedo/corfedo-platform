using Corfedo.Features.Fleet.Nodes;
using Corfedo.Features.Fleet.Publication;
using Corfedo.Testing.Postgres;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Fleet.Reconciliation;
using Corfedo.Features.Search.Reads;
using Microsoft.EntityFrameworkCore;
using Corfedo.Contracts.Repositories;
using Corfedo.Testing.Hosting.Events;
using Corfedo.Features.Engine;

namespace Corfedo.Features.Tests.Fleet.Serving;

/// <summary>PostgreSQL placement tests with direct production handlers and controlled nodes/artifacts, not engine interoperability.</summary>
[Trait("Category", "Integration")]
public sealed class ServingReplicaTests
{
    // A node's stored reservation holds per tenant its largest partition 0 size and resident bytes, beside the shards' sums; the repository
    // a plan reserves itself is left out.
    [Fact]
    public async Task Stored_reservations_hold_each_tenants_largest_partition_0()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync(shardCount: 3); await f.ReconcileAsync(build);
        await using var db = f.Forge.Identity.SystemDb();
        var shards = await db.IndexArtifacts.IgnoreQueryFilters().Where(a => a.BuildId == build.TargetBuildId && a.Kind == Corfedo.Data.Entities.Indexing.IndexArtifactKind.Shard)
            .ToArrayAsync(ct);
        var first = shards.Single(a => a.Ordinal == 0);
        var reserved = Assert.Single(await NodeCapacity.ReservedAsync(db, [node.Node.NodeId], null, ct));
        Assert.Equal((node.Node.NodeId, 3, shards.Sum(a => (decimal)a.SizeBytes), shards.Sum(a => (decimal)a.ResidentBytes)),
            (reserved.NodeId, reserved.Shards, reserved.DiskBytes, reserved.ResidentBytes));
        Assert.Equal(new LargestPartition { SizeBytes = first.SizeBytes, ResidentBytes = first.ResidentBytes }, Assert.Single(reserved.Tenants, x => x.Key == f.Tenant).Value);
        Assert.Equal(reserved.ResidentBytes + EngineLimits.ModuleIndexBaseBytes, reserved.MemoryBytes);
        Assert.Empty(await NodeCapacity.ReservedAsync(db, [node.Node.NodeId], f.RepositoryId, ct));
    }

    // READY shards split across two incomplete nodes must not count as even one complete copy, regardless of the configured replica count.
    [Fact]
    public async Task Union_of_partial_copies_cannot_publish()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); await ConfigureAsync(f, 2);
        var a = await RegisterAsync(f, "replica-a"); var b = await RegisterAsync(f, "replica-b");
        var build = await f.AcceptAsync(); await f.ReconcileAsync(build);
        var left = ServingFixture.Ready(await f.SnapshotAsync(a)); left.Artifacts[0].State = PlacementState.Loading;
        var right = ServingFixture.Ready(await f.SnapshotAsync(b)); right.Artifacts[1].State = PlacementState.Loading;
        await f.Control.Destination.InvokeSystemAsync(new ObserveEngineReadiness { Caller = EngineControlFixture.Caller(left.Node, NodeRole.Search), Input = left }, cancellationToken: TestContext.Current.CancellationToken);
        await f.Control.Destination.InvokeSystemAsync(new ObserveEngineReadiness { Caller = EngineControlFixture.Caller(right.Node, NodeRole.Search), Input = right }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(await f.PublishAsync(build)); await f.ReconcileAsync(build);
        await using var check = f.Forge.Identity.TenantDb();
        Assert.Equal(0, (await check.RepositoryReconciliations.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).TargetReadyReplicaCount);
        Assert.Null((await check.RepositoryPublications.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).ServingBuildId);
    }

    // A full exact report may contain a different repository's Loading build; its complete READY neighbor must still be publishable.
    [Fact]
    public async Task Loading_another_build_on_the_node_does_not_block_a_complete_ready_build()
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
        var node = await RegisterAsync(f, "replica-a");
        FleetRepositoryRun[] claims = [Assert.IsType<FleetRepositoryRun>(await f.ClaimAsync(first)), Assert.IsType<FleetRepositoryRun>(await f.ClaimAsync(second))];
        foreach (var claim in claims) await f.Control.Destination.InvokeSystemAsync(new ReconcileRepositoryPlacements { Run = claim }, TestContext.Current.CancellationToken);
        var snapshot = await f.SnapshotAsync(node); var report = ServingFixture.Ready(snapshot); Assert.Equal(4, report.Artifacts.Count);
        var loading = snapshot.Search.Where(p => p.Artifact.Content.Build.BuildId == EngineGuid.ToBytes(second.TargetBuildId)).Select(p => p.Artifact.ArtifactId).ToHashSet();
        foreach (var artifact in report.Artifacts.Where(a => loading.Contains(a.ArtifactId))) artifact.State = PlacementState.Loading;
        await f.Control.Destination.InvokeSystemAsync(new ObserveEngineReadiness { Caller = EngineControlFixture.Caller(report.Node, NodeRole.Search), Input = report }, cancellationToken: TestContext.Current.CancellationToken);
        // The readiness change requested both repositories' follow-up runs, which decide publication.
        foreach (var claim in claims) await f.CompleteAsync(claim);
        claims = [Assert.NotNull(await f.ClaimLeaseAsync(first, request: false)).Run, Assert.NotNull(await f.ClaimLeaseAsync(second, request: false)).Run];
        Assert.True(await f.Control.Destination.InvokeSystemAsync(new PublishRepositoryBuild { Run = claims[0] }, TestContext.Current.CancellationToken));
        // Publication advances the full snapshot, so renew the exact mixed report under that new authority.
        report.SnapshotRevision = (await f.SnapshotAsync(node)).SnapshotRevision;
        await f.Control.Destination.InvokeSystemAsync(new ObserveEngineReadiness { Caller = EngineControlFixture.Caller(report.Node, NodeRole.Search), Input = report }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(await f.Control.Destination.InvokeSystemAsync(new PublishRepositoryBuild { Run = claims[1] }, TestContext.Current.CancellationToken));
    }

    // Insufficient eligible nodes must leave accepted demand and controller operation intact while recording configured/eligible/ready counts.
    [Fact]
    public async Task Insufficient_replicas_are_explicit_durable_demand()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); await ConfigureAsync(f, 3);
        var node = await RegisterAsync(f, "replica-a"); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await ReadyAsync(f, node); await f.ReconcileAsync(build);
        Assert.False(await f.PublishAsync(build));
        await using var db = f.Forge.Identity.TenantDb(); var row = await db.RepositoryReconciliations.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(3, row.DesiredReplicaCount); Assert.Equal(1, row.EligibleNodeCount); Assert.Equal(1, row.TargetReadyReplicaCount);
        Assert.Equal(PlacementWaitingReason.InsufficientServingReplicas, row.WaitingReason);
        Assert.Equal(build.TargetBuildId, (await db.RepositoryPublications.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).TargetBuildId);
    }

    // A failed cutover must preserve the serving pointer, previous retirement state, captured policy and routing/audit authority together.
    [Fact]
    public async Task Retention_and_policy_capture_roll_back_with_failed_cutover()
    {
        var armed = false;
        // The faulted save is the cutover's, which writes the publication; the run's completion that follows it commits.
        var fault = new RollbackAfterSave(async (db, ct) =>
        {
            var publication = await db.RepositoryPublications.SingleAsync(ct);
            Assert.NotNull(publication.RetainedBuildId); Assert.NotNull(publication.RetainUntil);
            Assert.NotNull(publication.PublishedPolicyRevision);
        }, db => armed && db.ChangeTracker.Entries<RepositoryPublication>().Any());
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register, fault);
        var a = await RegisterAsync(f, "replica-a"); var first = await f.AcceptAsync();
        await f.ReconcileAsync(first); await ReadyAsync(f, a); Assert.True(await f.PublishAsync(first));
        var second = await f.AcceptAsync();
        await f.ReconcileAsync(second); await ReadyAsync(f, a);
        var before = await f.SnapshotAsync(a); long revision;
        await using (var db = f.Forge.Identity.TenantDb()) revision = (await db.TenantRoutingStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision;
        armed = true; await Assert.ThrowsAsync<InjectedCommitFailure>(() => f.PublishAsync(second)); armed = false;
        Assert.True(fault.Observed); Assert.Equal(before, await f.SnapshotAsync(a));
        await using var check = f.Forge.Identity.TenantDb(); var publication = await check.RepositoryPublications.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(first.TargetBuildId, publication.ServingBuildId); Assert.Null(publication.RetainedBuildId); Assert.Null(publication.RetainUntil);
        Assert.Equal(revision, (await check.TenantRoutingStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision);
        Assert.Single(await check.AuditEvents.Where(x => x.Action == "serving.build.published").ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // Canonical deletion's Fleet subscriber revokes both current and retained demand, then Control removes every copy without node acknowledgements.
    [Fact]
    public async Task Deletion_overrides_retention_before_any_unload()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var a = await RegisterAsync(f, "replica-a"); var first = await f.AcceptAsync();
        await f.ReconcileAsync(first); await ReadyAsync(f, a); Assert.True(await f.PublishAsync(first));
        var second = await f.AcceptAsync();
        await f.ReconcileAsync(second); await ReadyAsync(f, a); Assert.True(await f.PublishAsync(second));
        long revision;
        await using (var db = f.Forge.Identity.TenantDb()) revision = (await db.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision;
        var deleted = await f.Forge.Gateway(false).InvokeAsync(new DeleteRepositoryRequest { RepositoryId = f.RepositoryId, ExpectedRevision = revision }, f.Forge.Identity.Authority, TestContext.Current.CancellationToken);
        await RepositoryDeletionEvents.DeliverAsync(f.Control.Destination, f.Tenant, f.RepositoryId, deleted.FenceRevision, TestContext.Current.CancellationToken);
        await using (var db = f.Forge.Identity.TenantDb())
        {
            var publication = await db.RepositoryPublications.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Null(publication.ServingBuildId); Assert.Null(publication.RetainedBuildId); Assert.Null(publication.RetainUntil);
            Assert.Equal(4, await db.DesiredPlacements.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
        await f.ReconcileAsync(second); Assert.Empty((await f.SnapshotAsync(a)).Search);
        Assert.False(await f.PublishAsync(second));
    }

    // Configured replication requires all shards on every distinct copy; one missing READY copy must prevent cutover for both R=2 and R=3.
    [Theory]
    [InlineData(2)][InlineData(3)]
    public async Task Cutover_requires_every_configured_complete_copy(int replicas)
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        await ConfigureAsync(f, replicas);
        var nodes = new List<RegisterNodeRequest>();
        for (var i = 0; i < replicas; i++) nodes.Add(await RegisterAsync(f, "replica-" + i));
        var build = await f.AcceptAsync(); Assert.True(await f.ReconcileAsync(build));
        foreach (var node in nodes) Assert.Equal(2, (await f.SnapshotAsync(node)).Search.Count);
        foreach (var node in nodes.Take(replicas - 1)) await ReadyAsync(f, node);
        Assert.False(await f.PublishAsync(build));
        await ReadyAsync(f, nodes[^1]); Assert.True(await f.PublishAsync(build));
        await using var db = f.Forge.Identity.TenantDb(); var publication = await db.RepositoryPublications.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(build.TargetBuildId, publication.ServingBuildId); Assert.Equal(replicas, publication.PublishedReplicaCount);
        Assert.Equal(300, publication.PublishedRetentionSeconds); Assert.Equal(2, publication.PublishedPolicyRevision);
    }

    // A lowered replica count leaves more copies than it asks for. The surplus is removed: copies that are not ready go first, and among
    // ready copies the one on the first node by ID stays.
    [Fact]
    public async Task Lowered_replica_count_removes_surplus_copies_and_keeps_ready_ones_first()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); await ConfigureAsync(f, 3);
        var a = await RegisterAsync(f, "replica-a"); var b = await RegisterAsync(f, "replica-b"); var c = await RegisterAsync(f, "replica-c");
        var build = await f.AcceptAsync(); Assert.True(await f.ReconcileAsync(build));
        foreach (var node in new[] { a, b, c }) Assert.Equal(2, (await f.SnapshotAsync(node)).Search.Count);
        await ReadyAsync(f, b); await ReadyAsync(f, c);

        await ConfigureAsync(f, 2); Assert.True(await f.ReconcileAsync(build));
        Assert.Empty((await f.SnapshotAsync(a)).Search);
        Assert.Equal(2, (await f.SnapshotAsync(b)).Search.Count); Assert.Equal(2, (await f.SnapshotAsync(c)).Search.Count);

        await ConfigureAsync(f, 1); Assert.True(await f.ReconcileAsync(build));
        Assert.Equal(2, (await f.SnapshotAsync(b)).Search.Count); Assert.Empty((await f.SnapshotAsync(c)).Search);
        Assert.Empty((await f.SnapshotAsync(a)).Search);
    }

    // A surviving complete replica remains readable when another copy fails; reconciliation restores that same published build on spare capacity.
    [Fact]
    public async Task One_lost_copy_preserves_build_identity_and_repairs_redundancy()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); await ConfigureAsync(f, 2);
        var a = await RegisterAsync(f, "replica-a"); var b = await RegisterAsync(f, "replica-b");
        var build = await f.AcceptAsync(); await f.ReconcileAsync(build); await ReadyAsync(f, a); await ReadyAsync(f, b);
        Assert.True(await f.PublishAsync(build)); await ReadyAsync(f, a); await ReadyAsync(f, b);
        var spare = await RegisterAsync(f, "replica-c");
        await using (var db = f.Forge.Identity.SystemDb())
            await db.EngineNodes.Where(x => x.NodeId == a.Node.NodeId).ExecuteUpdateAsync(u => u.SetProperty(x => x.LastHeartbeatAt, DateTimeOffset.UtcNow.AddSeconds(-61)), cancellationToken: TestContext.Current.CancellationToken);
        await f.SweepAsync();
        await f.Forge.WaitForReadStateAsync();
        var read = await f.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead { RepositoryIds = [f.RepositoryId] }, TestContext.Current.CancellationToken);
        Assert.Equal(b.Node.NodeId, Assert.Single(read.Repositories).Node!.NodeId);
        Assert.True(await f.ReconcileAsync(build)); Assert.Empty((await f.SnapshotAsync(a)).Search);
        Assert.All((await f.SnapshotAsync(spare)).Search, x => Assert.Equal(EngineGuid.ToBytes(build.TargetBuildId), x.Artifact.Content.Build.BuildId));
        await using var check = f.Forge.Identity.TenantDb(); Assert.Equal(build.TargetBuildId, (await check.RepositoryPublications.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).ServingBuildId);
        Assert.Equal(1, (await check.RepositoryReconciliations.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).ServingReadyReplicaCount);
    }

    // Prospective normalized capacity selects a larger node, then a distinct known zone; new cheaper capacity must not relocate healthy copies.
    // The small node has no room for the tenant's module index rebuild beside the shards, the other zone's node room for one copy.
    [Fact]
    public async Task Capacity_and_zone_preferences_are_stable_after_assignment()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); await ConfigureAsync(f, 2);
        var small = await RegisterAsync(f, "a-small", "one", EngineLimits.ModuleIndexBuildBytes);
        var large = await RegisterAsync(f, "b-large", "one", 1024 * 1024 * 1024);
        var otherZone = await RegisterAsync(f, "c-zone", "two", 2 * (ulong)(EngineLimits.ModuleIndexBuildBytes + 2 * EngineLimits.ModuleIndexBaseBytes));
        var build = await f.AcceptAsync(); await f.ReconcileAsync(build);
        Assert.Empty((await f.SnapshotAsync(small)).Search);
        Assert.Equal(2, (await f.SnapshotAsync(large)).Search.Count); Assert.Equal(2, (await f.SnapshotAsync(otherZone)).Search.Count);
        var before = await f.SnapshotAsync(large);
        var newNode = await RegisterAsync(f, "d-new", "three", 2UL * 1024 * 1024 * 1024);
        Assert.False(await f.ReconcileAsync(build)); Assert.Equal(before, await f.SnapshotAsync(large)); Assert.Empty((await f.SnapshotAsync(newNode)).Search);
    }

    // One process refreshes: the target build loads beside the serving build, the cutover keeps the previous build desired beside the new
    // serving build until RetainUntil plus the read-deadline grace, and then only the previous build leaves the node.
    [Fact]
    public async Task One_process_refresh_holds_both_builds_and_unloads_only_the_retired_one()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var a = await RegisterAsync(f, "replica-a"); var first = await f.AcceptAsync();
        await f.ReconcileAsync(first); await ReadyAsync(f, a); Assert.True(await f.PublishAsync(first)); await ReadyAsync(f, a);
        var second = await f.AcceptAsync(); Assert.True(await f.ReconcileAsync(second));
        Assert.Equal(new HashSet<Guid> { first.TargetBuildId, second.TargetBuildId }, await BuildsAsync(f, a));
        await using (var db = f.Forge.Identity.TenantDb())
            Assert.Equal(PlacementWaitingReason.None, (await db.RepositoryReconciliations.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).WaitingReason);
        Assert.False(await f.PublishAsync(second));
        await ReadyAsync(f, a); Assert.True(await f.PublishAsync(second)); await ReadyAsync(f, a);
        await using (var db = f.Forge.Identity.TenantDb())
        {
            var publication = await db.RepositoryPublications.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(second.TargetBuildId, publication.ServingBuildId); Assert.Equal(first.TargetBuildId, publication.RetainedBuildId);
        }
        await ExpireAsync(f, TimeSpan.FromSeconds(1)); Assert.False(await f.ReconcileAsync(second));
        Assert.Equal(new HashSet<Guid> { first.TargetBuildId, second.TargetBuildId }, await BuildsAsync(f, a));
        await ExpireAsync(f, PastGrace); Assert.True(await f.ReconcileAsync(second));
        Assert.Equal(new HashSet<Guid> { second.TargetBuildId }, await BuildsAsync(f, a));
        await ReadyAsync(f, a); Assert.False(await f.ReconcileAsync(second));
        await using var check = f.Forge.Identity.TenantDb();
        var row = await check.RepositoryReconciliations.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ReconciliationOutcome.Converged, row.Outcome); Assert.Equal(1, row.ServingReadyReplicaCount);
    }

    // Two processes with room for one build each cannot prepare a third build while one previous copy is retained or within the
    // read-deadline grace after RetainUntil; expiry releases placement capacity without altering completion storage charges.
    [Fact]
    public async Task Two_process_refresh_waits_for_retention_and_does_not_release_artifact_storage()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var a = await RegisterAsync(f, "replica-a"); var first = await f.AcceptAsync();
        await f.ReconcileAsync(first); await ReadyAsync(f, a); Assert.True(await f.PublishAsync(first)); await ReadyAsync(f, a);
        await f.FillNodeAsync(a);
        var second = await f.AcceptAsync(); await f.ReconcileAsync(second);
        await using (var db = f.Forge.Identity.TenantDb())
            Assert.Equal(PlacementWaitingReason.RefreshRequiresTwoProcesses, (await db.RepositoryReconciliations.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).WaitingReason);
        var b = await RegisterAsync(f, "replica-b"); await f.ReconcileAsync(second); await ReadyAsync(f, b); Assert.True(await f.PublishAsync(second));
        await ReadyAsync(f, a); await ReadyAsync(f, b); await f.FillNodeAsync(b);
        var third = await f.AcceptAsync(); Assert.False(await f.ReconcileAsync(third)); Assert.False(await f.PublishAsync(third));
        DateTimeOffset? retirement;
        await using (var db = f.Forge.Identity.TenantDb())
        {
            var publication = await db.RepositoryPublications.SingleAsync(cancellationToken: TestContext.Current.CancellationToken); retirement = publication.RetainUntil;
            Assert.Equal(first.TargetBuildId, publication.RetainedBuildId);
            Assert.Equal(PlacementWaitingReason.Retention, (await db.RepositoryReconciliations.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).WaitingReason);
        }
        await ConfigureAsync(f, 1, 30);
        await f.Control.RestartAsync(); await f.ReconcileAsync(third);
        await using (var db = f.Forge.Identity.TenantDb()) Assert.Equal(retirement, (await db.RepositoryPublications.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).RetainUntil);
        long charge;
        await using (var db = f.Forge.Identity.SystemDb())
        { var capacity = await db.CompletionCapacities.SingleAsync(cancellationToken: TestContext.Current.CancellationToken); charge = capacity.ChargeBytes; }
        // Retained copies stay desired for the maximum read deadline after RetainUntil, so in-flight reads of the retained build complete.
        await ExpireAsync(f, TimeSpan.FromSeconds(1)); Assert.False(await f.ReconcileAsync(third)); Assert.False(await f.PublishAsync(third));
        await using (var db = f.Forge.Identity.TenantDb())
        {
            Assert.Equal(PlacementWaitingReason.Retention, (await db.RepositoryReconciliations.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).WaitingReason);
            Assert.NotEmpty(await db.DesiredPlacements.Where(p => p.BuildId == first.TargetBuildId).ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
        await ExpireAsync(f, PastGrace); Assert.True(await f.ReconcileAsync(third));
        Assert.All((await f.SnapshotAsync(a)).Search, x => Assert.Equal(EngineGuid.ToBytes(third.TargetBuildId), x.Artifact.Content.Build.BuildId));
        await ReadyAsync(f, a); Assert.True(await f.PublishAsync(third));
        await using var check = f.Forge.Identity.SystemDb(); var final = await check.CompletionCapacities.SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(charge, final.ChargeBytes);
    }

    // Spare 3R capacity (three processes with room for one build each) permits preparing the next target but must not permit a second
    // retained version or repair a failed historical copy; the cutover waits until the read-deadline grace after RetainUntil has passed.
    [Fact]
    public async Task Three_processes_prepare_but_cannot_cut_over_until_previous_retirement()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var a = await RegisterAsync(f, "replica-a"); var first = await f.AcceptAsync();
        await f.ReconcileAsync(first); await ReadyAsync(f, a); Assert.True(await f.PublishAsync(first)); await f.FillNodeAsync(a);
        var b = await RegisterAsync(f, "replica-b"); var second = await f.AcceptAsync();
        await f.ReconcileAsync(second); await ReadyAsync(f, b); Assert.True(await f.PublishAsync(second)); await f.FillNodeAsync(b);
        var c = await RegisterAsync(f, "replica-c"); var third = await f.AcceptAsync();
        Assert.True(await f.ReconcileAsync(third)); await ReadyAsync(f, c); Assert.False(await f.PublishAsync(third));
        await using (var db = f.Forge.Identity.SystemDb())
            await db.EngineNodes.Where(n => n.NodeId == a.Node.NodeId).ExecuteUpdateAsync(u => u.SetProperty(n => n.LastHeartbeatAt, DateTimeOffset.UtcNow.AddSeconds(-61)), cancellationToken: TestContext.Current.CancellationToken);
        await f.ReconcileAsync(third);
        Assert.All((await f.SnapshotAsync(c)).Search, p => Assert.Equal(EngineGuid.ToBytes(third.TargetBuildId), p.Artifact.Content.Build.BuildId));
        await using (var db = f.Forge.Identity.TenantDb())
            Assert.All(await db.DesiredPlacements.Where(p => p.BuildId == first.TargetBuildId).ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken), p => Assert.Equal(a.Node.NodeId, p.NodeId));
        await ExpireAsync(f, TimeSpan.FromSeconds(1)); await f.ReconcileAsync(third); Assert.False(await f.PublishAsync(third));
        await ExpireAsync(f, PastGrace); await f.ReconcileAsync(third); Assert.True(await f.PublishAsync(third));
        await using var check = f.Forge.Identity.TenantDb();
        Assert.Equal(second.TargetBuildId, (await check.RepositoryPublications.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).RetainedBuildId);
    }

    // Serving accepts a node of any engine release whose wire version and artifact formats this process supports; a node that
    // does not read the build's artifact format receives no placement.
    [Fact]
    public async Task Nodes_serve_by_wire_version_and_artifact_format_not_by_release()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var unreadable = await RegisterAsync(f, "a-unreadable");
        var other = await RegisterAsync(f, "b-other-release", release: "0.1.0-other.fixture"); var build = await f.AcceptAsync();
        await using (var db = f.Forge.Identity.SystemDb())
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE serving.engine_nodes SET \"SupportedArtifactFormats\" = '{{2}}' WHERE \"NodeId\" = {unreadable.Node.NodeId}", cancellationToken: TestContext.Current.CancellationToken);
        await f.ReconcileAsync(build); Assert.Empty((await f.SnapshotAsync(unreadable)).Search); Assert.Equal(2, (await f.SnapshotAsync(other)).Search.Count);
        await ReadyAsync(f, other); Assert.True(await f.PublishAsync(build));
    }

    // A node receives a build only when it registered the artifacts' storage backend and an artifact bound that holds the largest of
    // them, so it never refuses its set for either.
    [Theory]
    [InlineData("backend")]
    [InlineData("size")]
    public async Task Nodes_without_the_artifacts_backend_or_size_receive_no_placement(string limit)
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var limited = await RegisterAsync(f, "a-limited"); var other = await RegisterAsync(f, "b-other"); var build = await f.AcceptAsync();
        await using (var db = f.Forge.Identity.SystemDb())
            await db.EngineNodes.Where(n => n.NodeId == limited.Node.NodeId).ExecuteUpdateAsync(u =>
            {
                if (limit == "backend") u.SetProperty(n => n.StorageBackends, ["other"]);
                else u.SetProperty(n => n.MaximumArtifactBytes, 1);
            }, TestContext.Current.CancellationToken);
        await f.ReconcileAsync(build); Assert.Empty((await f.SnapshotAsync(limited)).Search); Assert.Equal(2, (await f.SnapshotAsync(other)).Search.Count);
    }

    private static async Task ConfigureAsync(ServingFixture f, int replicas, int retention = 300)
    {
        await using var db = f.Forge.Identity.SystemDb(); var revision = (await db.ServingPolicies.AsNoTracking().SingleAsync()).Revision;
        await f.ServingPolicy(db).RunAsync(new() { ExpectedRevision = revision, ReplicaCount = replicas, RetentionSeconds = retention }, default);
    }
    private static async Task<RegisterNodeRequest> RegisterAsync(ServingFixture f, string id, string? zone = null,
        ulong disk = 1024 * 1024 * 1024, string? release = null)
    {
        var node = EngineControlFixture.Registration(NodeRole.Search); node.Node.NodeId = id; node.Search.MaxDiskBytes = node.Search.ManagedMemoryBytes = disk;
        node.EngineRelease = release ?? EngineControlFixture.Release;
        Assert.Equal(LifecycleDecision.Accepted, (await f.Control.Destination.InvokeSystemAsync(new RegisterEngineNode { Caller = EngineControlFixture.Caller(node.Node, node.Role), Input = node })).Decision);
        if (zone is not null)
        {
            await using var db = f.Forge.Identity.SystemDb();
            await db.EngineNodes.Where(n => n.NodeId == id).ExecuteUpdateAsync(u => u.SetProperty(n => n.Zone, zone));
        }
        return node;
    }
    private static async Task ReadyAsync(ServingFixture f, RegisterNodeRequest node) =>
        Assert.True((await f.Control.Destination.InvokeSystemAsync(new ObserveEngineReadiness { Caller = EngineControlFixture.Caller(node.Node, NodeRole.Search), Input = ServingFixture.Ready(await f.SnapshotAsync(node)) })).IncarnationAccepted);
    private static async Task<HashSet<Guid>> BuildsAsync(ServingFixture f, RegisterNodeRequest node) =>
        (await f.SnapshotAsync(node)).Search.Select(x => EngineGuid.FromBytes(x.Artifact.Content.Build.BuildId)).ToHashSet();
    private static readonly TimeSpan PastGrace = TimeSpan.FromMilliseconds(Corfedo.Contracts.Search.CodeReadLimits.MaximumDeadlineMilliseconds + 1000);

    private static async Task ExpireAsync(ServingFixture f, TimeSpan ago)
    {
        // Controlled database history exercises expiry without claiming a naturally elapsed retention interval.
        await using var db = f.Forge.Identity.TenantDb();
        await db.RepositoryPublications.ExecuteUpdateAsync(u => u.SetProperty(x => x.RetainUntil, DateTimeOffset.UtcNow - ago));
    }
}
