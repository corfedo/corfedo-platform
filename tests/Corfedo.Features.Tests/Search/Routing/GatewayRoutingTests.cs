using Corfedo.Runtime.Security;
using Corfedo.Testing.Time;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Fleet;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.State;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using System.Data.Common;
using Corfedo.Contracts.Repositories;
using Corfedo.Features.Engine;

namespace Corfedo.Features.Tests.Search.Routing;

[Trait("Category", "Integration")]
public sealed class GatewayRoutingTests
{
    // An exact READY target is still unpublished; continuing on its build ID must not bypass serving/retained publication authority.
    [Fact]
    public async Task Continued_build_cannot_admit_an_unpublished_target()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        var read = await PrepareAsync(f, build.TargetBuildId); var route = Assert.Single(read.Repositories);
        Assert.True(read.Address!.Stale); Assert.Null(route.BuildId); Assert.Null(route.Node); Assert.Empty(route.Shards);
    }

    private static async Task<PreparedCodeRead> PrepareAsync(ServingFixture f, Guid? continued = null)
    {
        await f.Forge.WaitForReadStateAsync();
        return await Prepare(f, continued);
    }
    private static async Task<PreparedCodeRead> Prepare(ServingFixture f, Guid? continued) => continued is null
        ? await f.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead { RepositoryIds = [f.RepositoryId] }, TestContext.Current.CancellationToken)
        : await f.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead { Address = new() { Repository = await f.RepositoryNameAsync() }, ContinuedBuild = continued },
            TestContext.Current.CancellationToken);

    // Strict scopes deny missing access; only Gateway may prepare routes, and unpublished repositories have no serving identity.
    [Fact]
    public async Task Gateway_requires_current_scope_and_control_cannot_route_queries()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        foreach (var ids in new long[][] { [], [f.RepositoryId + 1], [f.RepositoryId, f.RepositoryId + 1] })
            Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => f.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead { RepositoryIds = ids }, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Equal(FailureCode.Unavailable, (await Assert.ThrowsAsync<OperationFailure>(() => f.Control.Destination.InvokeAsync(new SearchCodeRequest { Query = "test" }, new TrustedInvocation(AccessTransport.TestSender(InvocationChannel.Api), f.Forge.Identity.Authority with
            { Provenance = f.Forge.Identity.Authority.Provenance with { Channel = InvocationChannel.Api, Origin = InvocationChannel.Api } }), TestContext.Current.CancellationToken).AsTask())).Code);
        var unpublished = Assert.Single((await PrepareAsync(f)).Repositories);
        Assert.Null(unpublished.BuildId); Assert.Null(unpublished.Node);
    }

    // A continuation keeps its exact retained build through cutover; retention end makes it stale before asynchronous unloading.
    [Fact]
    public async Task Follow_up_uses_the_original_build_across_cutover_or_explicitly_loses_its_route()
    {
        var clock = new TestTimeProvider();
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register, time: clock); var firstNode = await f.RegisterSearchAsync(); var first = await f.AcceptAsync();
        await f.ReconcileAsync(first); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(firstNode))); await f.PublishAsync(first);
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(firstNode)));
        var initial = await PrepareAsync(f); var original = Assert.Single(initial.Repositories);
        Assert.Equal(first.TargetBuildId, original.BuildId); Assert.Equal(2, original.Shards.Count); Assert.NotNull(original.Node);
        var pinned = first.TargetBuildId;
        // The node holds the serving and the next build together, so it serves both routes after the cutover.
        var second = await f.AcceptAsync();
        await f.ReconcileAsync(second); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(firstNode))); Assert.True(await f.PublishAsync(second));
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(firstNode)));
        var serving = Assert.Single((await PrepareAsync(f)).Repositories);
        Assert.Equal(second.TargetBuildId, serving.BuildId); Assert.Equal(firstNode.Node.NodeId, serving.Node!.NodeId);
        var retained = Assert.Single((await PrepareAsync(f, pinned)).Repositories);
        Assert.Equal(first.TargetBuildId, retained.BuildId); Assert.Equal(firstNode.Node.NodeId, retained.Node!.NodeId);
        await f.ReconcileAsync(second);
        Assert.NotNull(Assert.Single((await PrepareAsync(f, pinned)).Repositories).Node);
        // Install a controlled short retirement promise before warming it, then let database time expire it without a sweep or revision change.
        await using (var db = f.Forge.Identity.TenantDb())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
            await db.RepositoryPublications.ExecuteUpdateAsync(u => u.SetProperty(x => x.RetainUntil, DateTimeOffset.UtcNow.AddSeconds(3)), cancellationToken: TestContext.Current.CancellationToken);
            (await db.TenantRoutingStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++;
            await db.SaveAuthorityAsync();
            await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }
        Assert.NotNull(Assert.Single((await PrepareAsync(f, pinned)).Repositories).Node);
        await f.Forge.StopFeedAsync(); clock.Advance(TimeSpan.FromSeconds(4));
        var expired = await Prepare(f, pinned); var unavailable = Assert.Single(expired.Repositories);
        Assert.True(expired.Address!.Stale); Assert.Null(unavailable.BuildId); Assert.Null(unavailable.Node); Assert.Empty(unavailable.Shards);
        Assert.True((await f.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead { RepositoryIds = [f.RepositoryId] }, TestContext.Current.CancellationToken)).RoutingRevision > initial.RoutingRevision);
    }

    // Cached routes must lose eligibility on a negative current report, watermark/heartbeat expiry or reincarnation without invalidation delivery.
    [Theory]
    [InlineData("readiness")][InlineData("watermark")][InlineData("heartbeat")][InlineData("incarnation")]
    public async Task Warm_route_cache_cannot_preserve_stale_node_authority_without_invalidation(string fault)
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node))); await f.PublishAsync(build);
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        Assert.NotNull(Assert.Single((await PrepareAsync(f)).Repositories).Node);
        if (fault == "incarnation") await f.RegisterSearchAsync();
        else if (fault == "readiness")
        {
            var report = ServingFixture.Ready(await f.SnapshotAsync(node));
            report.Artifacts[0].State = Corfedo.Engine.Protocol.V1.PlacementState.Failed;
            await f.ReportAsync(report);
        }
        else if (fault == "watermark")
        {
            await using var db = f.Forge.Identity.SystemDb();
            await db.NodeManifests.Where(x => x.NodeId == node.Node.NodeId).ExecuteUpdateAsync(update =>
                update.SetProperty(x => x.LastReadinessAt, DateTimeOffset.UtcNow.AddSeconds(-31)), cancellationToken: TestContext.Current.CancellationToken);
        }
        else
        {
            await using var db = f.Forge.Identity.SystemDb();
            await db.EngineNodes.Where(x => x.NodeId == node.Node.NodeId).ExecuteUpdateAsync(update => update.SetProperty(x => x.LastHeartbeatAt, DateTimeOffset.UtcNow.AddSeconds(-31)), cancellationToken: TestContext.Current.CancellationToken);
        }
        // Control's next assessment withdraws routability; the Gateway follows the announced change.
        await f.SweepAsync();
        await f.Forge.WaitForReadStateAsync();
        Assert.Null(Assert.Single((await PrepareAsync(f)).Repositories).Node);
    }

    // Publication changes routing, not the node's assignments: the snapshot is unchanged and the route is eligible without another report.
    [Fact]
    public async Task Publish_leaves_node_assignments_unchanged_and_the_route_eligible()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); var previous = await f.SnapshotAsync(node);
        await f.ReportAsync(ServingFixture.Ready(previous)); Assert.True(await f.PublishAsync(build));
        Assert.Equal(previous, await f.SnapshotAsync(node));
        Assert.Equal(node.Node.NodeId, Assert.Single((await PrepareAsync(f)).Repositories).Node?.NodeId);
    }

    // Another repository's new placement advances the node's full snapshot; this route's unchanged placements keep it eligible while
    // the Gateway recaptures the changed repository, and the node's authority does not move.
    [Fact]
    public async Task Unrelated_placement_change_keeps_the_route_eligible()
    {
        var barrier = new RecaptureBarrier();
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register, gatewayInterceptor: barrier);
        var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node))); await f.PublishAsync(build);
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        var before = await f.SnapshotAsync(node);
        var unrelated = await f.AcceptAsync(await OtherRepositoryAsync(f)); await f.ReconcileAsync(unrelated);
        var after = await f.SnapshotAsync(node);
        Assert.True(after.SnapshotRevision > before.SnapshotRevision); Assert.Equal(before.Search.Count + 2, after.Search.Count);
        // The node store loads announced node changes in the background; the authority below must be the loaded current one.
        await f.Forge.WaitForReadStateAsync();
        Assert.Equal(node.Node.NodeId, Assert.Single((await PrepareAsync(f)).Repositories).Node?.NodeId);

        var nodes = f.Forge.GatewayServices.GetRequiredService<NodeStore>();
        var authority = nodes.Nodes[node.Node.NodeId].AuthorityRevision;
        var loading = ServingFixture.Ready(after);
        var unrelatedIds = after.Search.Where(p => p.Artifact.Content.Build.BuildId == EngineGuid.ToBytes(unrelated.TargetBuildId))
            .Select(p => p.Artifact.ArtifactId).ToHashSet();
        foreach (var artifact in loading.Artifacts.Where(a => unrelatedIds.Contains(a.ArtifactId)))
            artifact.State = Corfedo.Engine.Protocol.V1.PlacementState.Loading;
        PreparedCodeRead held;
        barrier.Hold();
        try
        {
            await f.ReportAsync(loading);
            await barrier.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            held = await Prepare(f, null); Assert.Equal(node.Node.NodeId, Assert.Single(held.Repositories).Node?.NodeId);
        }
        finally { barrier.Release(); }
        Assert.Equal(node.Node.NodeId, Assert.Single((await PrepareAsync(f)).Repositories).Node?.NodeId);
        Assert.Equal(authority, nodes.Nodes[node.Node.NodeId].AuthorityRevision);
        var confirmed = await f.Forge.GatewayReads.ConfirmAsync(new ConfirmCodeRead { Snapshot = held }, TestContext.Current.CancellationToken);
        Assert.Equal(Assert.Single(held.Repositories).Node, Assert.Single(confirmed.Repositories).Node);
    }

    // A drain changes the node's state and nothing a route depends on, and announces no node change to Gateways: no route is recaptured,
    // a read prepared before the drain is confirmed on the node and new reads are routed to it. The Gateway's node store shows the state
    // after Control's next observation.
    [Fact]
    public async Task Drain_of_a_routed_node_does_not_interrupt_reads()
    {
        var barrier = new RecaptureBarrier();
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register, gatewayInterceptor: barrier);
        var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync(); var id = node.Node.NodeId;
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node))); Assert.True(await f.PublishAsync(build));
        var held = await PrepareAsync(f); Assert.Equal(id, Assert.Single(held.Repositories).Node?.NodeId);
        var nodes = f.Forge.GatewayServices.GetRequiredService<NodeStore>();
        var active = nodes.Nodes[id]; Assert.Equal(Corfedo.Data.Entities.Fleet.EngineNodeState.Active, active.State);
        barrier.Hold();
        try
        {
            await f.Control.DrainAsync(id); await f.SweepAsync();
            await Corfedo.Testing.Processes.Eventual.UntilAsync(() => Task.FromResult(nodes.Nodes[id].State == Corfedo.Data.Entities.Fleet.EngineNodeState.Draining),
                "the draining node in the Gateway's node store");
            // The feed is applied and no recapture waits or runs; the barrier would hold one.
            await f.Forge.WaitForReadStateAsync(); Assert.False(barrier.Entered.Task.IsCompleted);
            Assert.True(nodes.Nodes[id].Routable); Assert.True(RoutingView.SameQualification(active, nodes.Nodes[id]));
            Assert.Equal(active.AuthorityRevision, nodes.Nodes[id].AuthorityRevision);
            Assert.Equal(id, Assert.Single((await Prepare(f, null)).Repositories).Node?.NodeId);
            var confirmed = await f.Forge.GatewayReads.ConfirmAsync(new ConfirmCodeRead { Snapshot = held }, TestContext.Current.CancellationToken);
            Assert.Equal(Assert.Single(held.Repositories).Node, Assert.Single(confirmed.Repositories).Node);
        }
        finally { barrier.Release(); }
        Assert.Equal(id, Assert.Single((await PrepareAsync(f)).Repositories).Node?.NodeId);
    }

    // The Gateway trusts Control's routability only while Control's observation is current; a stalled sweep fails reads closed and the next
    // sweep restores them.
    [Fact]
    public async Task Routes_need_a_current_control_observation()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node))); Assert.True(await f.PublishAsync(build));
        await f.Forge.WaitForReadStateAsync();
        Assert.Equal(node.Node.NodeId, Assert.Single((await PrepareAsync(f)).Repositories).Node?.NodeId);
        await using (var db = f.Forge.Identity.SystemDb())
        {
            var stale = (await FleetDatabaseClock.ReadAsync(db, TestContext.Current.CancellationToken)).AddSeconds(-31);
            await db.FleetObservations.IgnoreQueryFilters().ExecuteUpdateAsync(u => u.SetProperty(x => x.ObservedUntil, stale)
                .SetProperty(x => x.GapStartedAt, stale).SetProperty(x => x.ObservingSince, stale), TestContext.Current.CancellationToken);
            Corfedo.Runtime.Changes.ChangeFeed.Record(db, Corfedo.Data.Entities.System.ChangeKind.FleetObservation, null, null, 1);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await Corfedo.Testing.Processes.Eventual.UntilAsync(async () => Assert.Single((await PrepareAsync(f)).Repositories).Replicas.Count == 0,
            "routes withdrawn while Control's observation is stale");
        await f.SweepAsync();
        await Corfedo.Testing.Processes.Eventual.UntilAsync(async () => Assert.Single((await PrepareAsync(f)).Repositories).Node?.NodeId == node.Node.NodeId,
            "routes restored by the next sweep");
    }

    // A placement removed from a node leaves the route when the repository is recaptured, although the node itself stays fresh.
    [Fact]
    public async Task Removed_placement_leaves_the_route_while_its_node_stays_fresh()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); await SetReplicasAsync(f, 2);
        var nodes = new[] { await f.RegisterSearchAsync(), await f.RegisterSearchAsync("dev-search-2") }; var build = await f.AcceptAsync();
        await f.ReconcileAsync(build);
        foreach (var node in nodes) await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        Assert.True(await f.PublishAsync(build));
        Assert.Equal(2, Assert.Single((await PrepareAsync(f)).Repositories).Replicas.Count);
        await SetReplicasAsync(f, 1); await f.ReconcileAsync(build);
        var kept = Assert.Single(Assert.Single((await PrepareAsync(f)).Repositories).Replicas).Node.NodeId;
        var removed = Assert.Single(nodes, x => x.Node.NodeId != kept);
        Assert.Empty((await f.SnapshotAsync(removed)).Search);
        var now = f.Forge.GatewayServices.GetRequiredService<Corfedo.Runtime.Changes.ChangeFeedClock>().DatabaseNow;
        Assert.True(f.Forge.GatewayServices.GetRequiredService<NodeStore>().Current(now)[removed.Node.NodeId].Routable);
    }

    private static async Task SetReplicasAsync(ServingFixture f, int replicas)
    {
        await using var db = f.Forge.Identity.SystemDb();
        var policy = await db.ServingPolicies.SingleAsync(TestContext.Current.CancellationToken);
        policy.ReplicaCount = replicas; policy.Revision++;
        await db.SaveAuthorityAsync();
    }

    private static async Task<long> OtherRepositoryAsync(ServingFixture f)
    {
        f.Forge.Pages[1] = new() { Repositories = [ForgeTestFixture.Repository(42), ForgeTestFixture.Repository(43)], HasMore = false };
        await using var db = f.Forge.Identity.TenantDb();
        var rule = await db.DiscoveryRules.SingleAsync(TestContext.Current.CancellationToken);
        await f.Forge.DiscoverAsync(rule);
        f.Forge.BuildRepository = ForgeTestFixture.Repository(43);
        return (await db.Repositories.SingleAsync(x => x.ExternalRepositoryId == "43", TestContext.Current.CancellationToken)).RepositoryId;
    }

    // Current revocation and canonical deletion must deny both new reads and response confirmation despite a warm cache.
    [Fact]
    public async Task Revocation_and_deletion_deny_admission_and_result_confirmation_without_cache_hints()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node))); await f.PublishAsync(build);
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        var prepared = await PrepareAsync(f); Assert.NotNull(Assert.Single(prepared.Repositories).Node);
        await using (var db = f.Forge.Identity.TenantDb())
        {
            var membership = await db.Memberships.SingleAsync(x => x.ActorId == f.Forge.Identity.Actor, cancellationToken: TestContext.Current.CancellationToken);
            membership.State = MembershipState.Suspended;
            (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++;
            await db.SaveAuthorityAsync();
        }
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => PrepareAsync(f))).Code);
        await f.Forge.WaitForReadStateAsync();
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => f.Forge.GatewayReads.ConfirmAsync(new ConfirmCodeRead { Snapshot = prepared }, TestContext.Current.CancellationToken).AsTask())).Code);
        long revision;
        await using (var db = f.Forge.Identity.TenantDb())
        {
            (await db.Memberships.SingleAsync(x => x.ActorId == f.Forge.Identity.Actor, cancellationToken: TestContext.Current.CancellationToken)).State = MembershipState.Active;
            revision = (await db.Repositories.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision;
            (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++;
            await db.SaveAuthorityAsync();
        }
        await f.Forge.Gateway(false).InvokeAsync(new DeleteRepositoryRequest { RepositoryId = f.RepositoryId, ExpectedRevision = revision }, f.Forge.Identity.Authority, TestContext.Current.CancellationToken);
        await f.Forge.WaitForReadStateAsync();
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => f.Forge.GatewayReads.ConfirmAsync(new ConfirmCodeRead { Snapshot = prepared }, TestContext.Current.CancellationToken).AsTask())).Code);
    }

    // A cached route cannot admit protected work when PostgreSQL authorization is unavailable.
    [Fact]
    public async Task Warm_cache_admits_reads_while_feed_is_fresh_without_session_table_reads()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node))); await f.PublishAsync(build);
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        Assert.NotNull(Assert.Single((await PrepareAsync(f)).Repositories).Node);
        await f.Forge.Identity.Database.RevokeSessionReadsAsync(f.Forge.ObservedConnectionString);
        Assert.NotNull(Assert.Single((await PrepareAsync(f)).Repositories).Node);
    }

    // A cutover committed during a capture cannot mix with it: the next capture holds the retained build on its unchanged node and the target on
    // the new one (the first node has no room for both builds).
    [Fact]
    public async Task Routing_snapshot_cannot_mix_cutover_and_removed_observations_across_queries()
    {
        var barrier = new CutoverDuringRead();
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register, gatewayInterceptor: barrier);
        var firstNode = await f.RegisterSearchAsync(); var first = await f.AcceptAsync();
        await f.ReconcileAsync(first); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(firstNode))); await f.PublishAsync(first);
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(firstNode)));
        await f.FillNodeAsync(firstNode);
        var secondNode = await f.RegisterSearchAsync("dev-search-2"); var second = await f.AcceptAsync();
        await f.ReconcileAsync(second); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(secondNode)));
        barrier.DuringRead = async () => { Assert.True(await f.PublishAsync(second)); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(secondNode))); await f.ReconcileAsync(second); };
        await using (var db = f.Forge.Identity.TenantDb())
        {
            (await db.TenantRoutingStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++;
            await db.SaveAuthorityAsync();
        }
        await Corfedo.Testing.Processes.Eventual.UntilAsync(() => Task.FromResult(barrier.Observed), "cutover during routing capture");
        Assert.True(barrier.Observed);
        var retained = Assert.Single((await PrepareAsync(f, first.TargetBuildId)).Repositories);
        Assert.Equal(first.TargetBuildId, retained.BuildId); Assert.Equal(firstNode.Node.NodeId, retained.Node!.NodeId); Assert.Equal(2, retained.Shards.Count);
        var next = Assert.Single((await PrepareAsync(f)).Repositories);
        Assert.Equal(second.TargetBuildId, next.BuildId); Assert.Equal(secondNode.Node.NodeId, next.Node!.NodeId);
    }

    // Holds the Gateway's routing captures while armed.
    private sealed class RecaptureBarrier : DbCommandInterceptor
    {
        private TaskCompletionSource? _held;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Hold() => Volatile.Write(ref _held, new(TaskCreationOptions.RunContinuationsAsynchronously));
        public void Release() => Volatile.Read(ref _held)?.TrySetResult();
        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _held) is { } held && command.CommandText.Contains("Gateway routing publications", StringComparison.Ordinal))
            {
                Entered.TrySetResult(); await held.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    private sealed class CutoverDuringRead : DbCommandInterceptor
    {
        public Func<Task>? DuringRead { get; set; }
        public bool Observed { get; private set; }
        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (DuringRead is { } action && command.CommandText.Contains("FROM serving.repository_publications", StringComparison.Ordinal))
            {
                DuringRead = null; await action(); Observed = true;
            }
            return result;
        }
    }
}
