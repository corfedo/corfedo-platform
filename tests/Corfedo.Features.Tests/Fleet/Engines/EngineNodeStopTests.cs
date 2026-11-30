using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Data.Entities.System;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Fleet;
using Corfedo.Features.Fleet.NodeChanges;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Fleet.Engines;

/// <summary>
/// A search node's stop announcement: the node is unroutable and fenced until its next registration, keeps its state and keeps its copies
/// while its last heartbeat is within the timeout plus grace.
/// </summary>
[Trait("Category", "Integration")]
public sealed class EngineNodeStopTests
{
    // A restart: the copy stays on the stopped node though another node is free, the repository is unavailable meanwhile, and the next
    // incarnation receives the same placements and is routable after its first exact report.
    [Fact]
    public async Task Stopped_node_keeps_its_copies_and_serves_again_after_its_next_registration_reports()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node))); Assert.True(await f.PublishAsync(build));
        var held = await PlacementsAsync(f, node); Assert.NotEmpty(held);
        var before = await NodeAsync(f, node); Assert.True(before.Routable); Assert.Null(before.StoppedAt);
        var changes = await NodeChangesAsync(f, node);

        Assert.Equal(LifecycleDecision.Accepted, await StopAsync(f, node));
        var stopped = await NodeAsync(f, node);
        Assert.NotNull(stopped.StoppedAt); Assert.False(stopped.Routable); Assert.Equal(EngineNodeState.Active, stopped.State);
        Assert.Equal(before.AuthorityRevision + 1, stopped.AuthorityRevision); Assert.Equal(changes + 1, await NodeChangesAsync(f, node));
        await f.RegisterSearchAsync("dev-search-2");
        Assert.False(await f.ReconcileAsync(build)); Assert.Equal(held, await PlacementsAsync(f, node));
        Assert.Equal(ReconciliationOutcome.Unavailable, await OutcomeAsync(f));

        var next = await f.RegisterSearchAsync();
        var registered = await NodeAsync(f, node);
        Assert.Null(registered.StoppedAt); Assert.False(registered.Routable); Assert.Equal(EngineNodeState.Active, registered.State);
        Assert.NotEqual(stopped.Incarnation, registered.Incarnation);
        Assert.False(await f.ReconcileAsync(build)); Assert.Equal(held, await PlacementsAsync(f, node));
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(next)));
        Assert.True((await NodeAsync(f, node)).Routable);
        await f.ReconcileAsync(build); Assert.Equal(ReconciliationOutcome.Converged, await OutcomeAsync(f));
    }

    // Nothing that arrives after the announcement makes the node routable or its copy ready: the incarnation's heartbeat and readiness
    // report are refused, and Control's assessments keep the node unroutable.
    [Fact]
    public async Task Late_heartbeat_readiness_report_and_assessment_do_not_restore_a_stopped_node()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); var snapshot = await f.SnapshotAsync(node); var generation = await f.ReportAsync(ServingFixture.Ready(snapshot));
        Assert.True((await NodeAsync(f, node)).Routable);
        Assert.Equal(LifecycleDecision.Accepted, await StopAsync(f, node));
        var stopped = await NodeAsync(f, node); var readiness = await ManifestAsync(f, node);

        var id = node.Node.NodeId;
        Assert.Equal(LifecycleDecision.Fenced, (await f.Control.Client.HeartbeatAsync(new() { Node = node.Node, Sequence = 1, ReadinessGeneration = generation },
            f.Headers(id), cancellationToken: ct)).Decision);
        Assert.False((await f.Client.ReportReadinessAsync(ServingFixture.Ready(snapshot), f.Headers(id), cancellationToken: ct)).IncarnationAccepted);
        await f.SweepAsync();
        await NodeChangeExecutor.ApplyAsync(id, f.Control.Destination, ct);

        var after = await NodeAsync(f, node);
        Assert.False(after.Routable);
        Assert.Equal((stopped.StoppedAt, stopped.LastHeartbeatAt, stopped.HeartbeatSequence, stopped.AuthorityRevision),
            (after.StoppedAt, after.LastHeartbeatAt, after.HeartbeatSequence, after.AuthorityRevision));
        var kept = await ManifestAsync(f, node);
        Assert.Equal((readiness.ReadinessGeneration, readiness.LastReadinessAt), (kept.ReadinessGeneration, kept.LastReadinessAt));
        Assert.False(await f.PublishAsync(build));
    }

    [Fact]
    public async Task Stopped_incarnation_is_fenced_and_a_repeated_stop_changes_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        var id = node.Node.NodeId;
        Assert.Equal(LifecycleDecision.Accepted, await StopAsync(f, node));
        var stopped = await NodeAsync(f, node);

        Assert.Equal(LifecycleDecision.Accepted, await StopAsync(f, node));
        Assert.Equal(LifecycleDecision.Fenced, (await f.Control.Client.RegisterNodeAsync(node, f.Headers(id), cancellationToken: ct)).Decision);
        Assert.Equal(LifecycleDecision.Fenced, (await f.Control.Client.HeartbeatAsync(new() { Node = node.Node, Sequence = 1 }, f.Headers(id), cancellationToken: ct)).Decision);
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => f.SnapshotAsync(node))).Code);
        var after = await NodeAsync(f, node);
        Assert.Equal((stopped.StoppedAt, stopped.Incarnation, stopped.AuthorityRevision), (after.StoppedAt, after.Incarnation, after.AuthorityRevision));
    }

    [Fact]
    public async Task Stop_of_an_unknown_node_or_an_older_incarnation_gets_a_decision_and_changes_nothing()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var unknown = EngineControlFixture.Registration(NodeRole.Search);
        Assert.Equal(LifecycleDecision.Reregister, await StopAsync(f, unknown));
        await using (var db = f.Forge.Identity.SystemDb())
            Assert.False(await db.EngineNodes.AnyAsync(x => x.NodeId == unknown.Node.NodeId, TestContext.Current.CancellationToken));

        var old = await f.RegisterSearchAsync(); var current = await f.RegisterSearchAsync();
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(current)));
        var before = await NodeAsync(f, current); Assert.True(before.Routable);
        Assert.Equal(LifecycleDecision.Fenced, await StopAsync(f, old));
        var after = await NodeAsync(f, current);
        Assert.Null(after.StoppedAt); Assert.True(after.Routable); Assert.Equal(before.AuthorityRevision, after.AuthorityRevision);
    }

    // The process does not return: the copy stays while the last heartbeat is within the timeout plus grace and moves to another node after
    // it, as for a node that crashed. The stop stays recorded.
    [Fact]
    public async Task Stopped_node_that_does_not_return_loses_its_copies_after_the_grace_period()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var first = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(first))); Assert.True(await f.PublishAsync(build));
        var held = await PlacementsAsync(f, first);
        Assert.Equal(LifecycleDecision.Accepted, await StopAsync(f, first));
        var second = await f.RegisterSearchAsync("dev-search-2");

        await SetHeartbeatAsync(f, first, 31);
        Assert.False(await f.ReconcileAsync(build)); Assert.Equal(held, await PlacementsAsync(f, first));
        await SetHeartbeatAsync(f, first, 61);
        Assert.True(await f.ReconcileAsync(build));
        Assert.Empty(await PlacementsAsync(f, first)); Assert.Equal(held.Length, (await f.SnapshotAsync(second)).Search.Count);
        var node = await NodeAsync(f, first);
        Assert.NotNull(node.StoppedAt); Assert.Equal(EngineNodeState.Active, node.State); Assert.Equal(EngineNodeHealth.Missing, node.Health);
    }

    [Fact]
    public async Task Stopped_node_receives_no_new_copies_until_it_registers_again()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        Assert.Equal(LifecycleDecision.Accepted, await StopAsync(f, node));
        Assert.False(await f.ReconcileAsync(build)); Assert.Empty(await PlacementsAsync(f, node));
        await using (var db = f.Forge.Identity.TenantDb())
        {
            var status = await db.RepositoryReconciliations.SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal((ReconciliationOutcome.WaitingForCapacity, 0, PlacementWaitingReason.Nodes), (status.Outcome, status.EligibleNodeCount, status.WaitingReason));
        }
        await f.RegisterSearchAsync();
        Assert.True(await f.ReconcileAsync(build)); Assert.NotEmpty(await PlacementsAsync(f, node));
    }

    // The first registration creates the node active; a later incarnation leaves the state as it is.
    [Fact]
    public async Task Registration_of_a_new_incarnation_keeps_the_state_of_the_node()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        Assert.Equal(EngineNodeState.Active, (await NodeAsync(f, node)).State);
        await using (var db = f.Forge.Identity.SystemDb())
            Assert.Equal(1, await db.EngineNodes.IgnoreQueryFilters().Where(x => x.NodeId == node.Node.NodeId)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.State, EngineNodeState.Draining), TestContext.Current.CancellationToken));
        Assert.Equal(LifecycleDecision.Accepted, await StopAsync(f, node));
        await f.RegisterSearchAsync();
        var registered = await NodeAsync(f, node);
        Assert.Equal(EngineNodeState.Draining, registered.State); Assert.Null(registered.StoppedAt);
    }

    // Indexers announce no stop: the call is rejected, and the indexer stays unfenced.
    [Fact]
    public async Task Stop_of_an_indexer_is_rejected_and_changes_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await EngineControlFixture.CreateAsync(TestOperations.Operations); var request = EngineControlFixture.Registration();
        Assert.Equal(LifecycleDecision.Accepted, (await f.Client.RegisterNodeAsync(request, f.Headers(), cancellationToken: ct)).Decision);
        await using var db = f.Identity.SystemDb();
        var row = db.EngineNodes.AsNoTracking().Where(x => x.NodeId == request.Node.NodeId);
        var changes = db.ChangeFeed.IgnoreQueryFilters().Where(x => x.Kind == ChangeKind.Node && x.Key == request.Node.NodeId);
        var before = await row.SingleAsync(ct); var recorded = await changes.CountAsync(ct);

        Assert.Equal(LifecycleDecision.Rejected, (await f.Client.StopNodeAsync(new() { Node = request.Node }, f.Headers(), cancellationToken: ct)).Decision);
        var after = await row.SingleAsync(ct);
        Assert.Null(after.StoppedAt); Assert.Equal(before.AuthorityRevision, after.AuthorityRevision); Assert.Equal(recorded, await changes.CountAsync(ct));
        Assert.Equal(LifecycleDecision.Accepted, (await f.Client.HeartbeatAsync(new() { Node = request.Node, Sequence = 1 }, f.Headers(), cancellationToken: ct)).Decision);
    }

    private static async Task<LifecycleDecision> StopAsync(ServingFixture f, RegisterNodeRequest node) =>
        (await f.Control.Client.StopNodeAsync(new() { Node = node.Node }, f.Headers(node.Node.NodeId), cancellationToken: TestContext.Current.CancellationToken)).Decision;

    private static async Task<EngineNode> NodeAsync(ServingFixture f, RegisterNodeRequest node)
    {
        await using var db = f.Forge.Identity.SystemDb();
        return await db.EngineNodes.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.NodeId == node.Node.NodeId, TestContext.Current.CancellationToken);
    }

    private static async Task<NodeManifestState> ManifestAsync(ServingFixture f, RegisterNodeRequest node)
    {
        await using var db = f.Forge.Identity.SystemDb();
        return await db.NodeManifests.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.NodeId == node.Node.NodeId, TestContext.Current.CancellationToken);
    }

    // The node's desired placements with their assignment revisions.
    private static async Task<string[]> PlacementsAsync(ServingFixture f, RegisterNodeRequest node)
    {
        await using var db = f.Forge.Identity.SystemDb();
        return await db.DesiredPlacements.IgnoreQueryFilters().Where(x => x.NodeId == node.Node.NodeId).OrderBy(x => x.BuildId).ThenBy(x => x.Ordinal)
            .Select(x => $"{x.BuildId}/{x.Kind}/{x.Ordinal}@{x.AssignmentRevision}").ToArrayAsync(TestContext.Current.CancellationToken);
    }

    private static async Task<int> NodeChangesAsync(ServingFixture f, RegisterNodeRequest node)
    {
        await using var db = f.Forge.Identity.SystemDb();
        return await db.ChangeFeed.IgnoreQueryFilters().CountAsync(x => x.Kind == ChangeKind.Node && x.Key == node.Node.NodeId, TestContext.Current.CancellationToken);
    }

    private static async Task<ReconciliationOutcome> OutcomeAsync(ServingFixture f)
    {
        await using var db = f.Forge.Identity.TenantDb();
        return (await db.RepositoryReconciliations.SingleAsync(TestContext.Current.CancellationToken)).Outcome;
    }

    // Moves the node's last heartbeat into the past and runs one health sweep.
    private static async Task SetHeartbeatAsync(ServingFixture f, RegisterNodeRequest node, int seconds)
    {
        await using (var db = f.Forge.Identity.SystemDb())
        {
            var now = await FleetDatabaseClock.ReadAsync(db, TestContext.Current.CancellationToken);
            Assert.Equal(1, await db.EngineNodes.IgnoreQueryFilters().Where(x => x.NodeId == node.Node.NodeId)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.LastHeartbeatAt, now.AddSeconds(-seconds)), TestContext.Current.CancellationToken));
        }
        await f.SweepAsync();
    }
}
