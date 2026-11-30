using Corfedo.Data.Entities.Fleet;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Fleet;
using Corfedo.Features.Fleet.Health;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Fleet.Controller;

[Trait("Category", "Integration")]
public sealed class ObservationWindowTests
{
    [Fact]
    public async Task Control_gap_changes_no_health_placement_or_assignment_revision()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); var generation = await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node))); Assert.True(await f.PublishAsync(build));
        // A second node would take the build if the first one counted as lost.
        await f.RegisterSearchAsync("dev-search-2");
        await SweepAsync(f);
        var before = await StateAsync(f, node);
        // The node's last heartbeat came 2 s before Control stopped observing; observation resumes 62 s later.
        await InterruptAsync(f, node, heartbeatSeconds: 64, observedSeconds: 62);
        // A reconciliation that runs before the first sweep treats the unrenewed window as the interruption.
        Assert.False(await f.ReconcileAsync(build));
        // Routability follows the raw heartbeat: the node takes no reads until it reports again, and its health does not change.
        Assert.True(await SweepAsync(f, node));
        Assert.False(await RoutableAsync(f, node));
        await f.HeartbeatAsync(node, 1, generation);
        Assert.True(await RoutableAsync(f, node));
        Assert.False(await f.ReconcileAsync(build));
        Assert.Equal(before, await StateAsync(f, node));
        Assert.Equal(EngineNodeHealth.Healthy, await HealthAsync(f, node));
    }

    // Control alone decides routability: an active node with an admitted credential, a recent raw heartbeat and a current readiness report.
    [Fact]
    public async Task Routability_follows_readiness_heartbeat_and_drain_without_changing_health()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        Assert.False(await RoutableAsync(f, node));
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        Assert.True(await RoutableAsync(f, node));
        await f.ExpireReadinessAsync(node);
        Assert.False(await RoutableAsync(f, node)); Assert.Equal(EngineNodeHealth.Healthy, await HealthAsync(f, node));
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        Assert.True(await RoutableAsync(f, node));
        await SetHeartbeatAsync(f, node, 31);
        Assert.True(await SweepAsync(f, node)); Assert.False(await RoutableAsync(f, node));
    }

    // The changes that can end eligibility clear routability in their own transaction, before any assessment.
    [Theory]
    [InlineData("register")] [InlineData("stop")] [InlineData("readiness")]
    public async Task Eligibility_changes_clear_routability_before_any_assessment(string change)
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        Assert.True(await RoutableAsync(f, node));
        var id = node.Node.NodeId; var ct = TestContext.Current.CancellationToken;
        if (change == "register")
        {
            var again = EngineControlFixture.Registration(NodeRole.Search); again.Node.NodeId = id;
            again.Search.MaxDiskBytes = node.Search.MaxDiskBytes; again.Search.ManagedMemoryBytes = node.Search.ManagedMemoryBytes;
            Assert.Equal(LifecycleDecision.Accepted, (await f.Control.Client.RegisterNodeAsync(again, f.Headers(id), cancellationToken: ct)).Decision);
        }
        else if (change == "stop") Assert.Equal(LifecycleDecision.Accepted, (await f.Control.Client.StopNodeAsync(new() { Node = node.Node }, f.Headers(id), cancellationToken: ct)).Decision);
        else
        {
            // A report that omits an assigned artifact is inexact and loses the watermark.
            var report = ServingFixture.Ready(await f.SnapshotAsync(node)); report.Artifacts.RemoveAt(0);
            Assert.True((await f.Client.ReportReadinessAsync(report, f.Headers(id), cancellationToken: ct)).IncarnationAccepted);
        }
        Assert.False(await RoutableAsync(f, node));
    }

    // Control's node change job reassesses the node, which restores routability that still holds.
    [Fact]
    public async Task Node_change_handler_reassesses_routability()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        await using (var db = f.Forge.Identity.SystemDb())
            Assert.Equal(1, await db.EngineNodes.IgnoreQueryFilters().Where(x => x.NodeId == node.Node.NodeId)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.Routable, false), TestContext.Current.CancellationToken));
        await Corfedo.Features.Fleet.NodeChanges.NodeChangeExecutor.ApplyAsync(node.Node.NodeId, f.Control.Destination, TestContext.Current.CancellationToken);
        Assert.True(await RoutableAsync(f, node));
    }

    [Fact]
    public async Task Silence_while_control_observes_makes_the_node_stale_then_missing()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        await SweepAsync(f);
        await SetHeartbeatAsync(f, node, 31);
        Assert.True(await SweepAsync(f, node)); Assert.Equal(EngineNodeHealth.Stale, await HealthAsync(f, node));
        await SetHeartbeatAsync(f, node, 61);
        Assert.True(await SweepAsync(f, node)); Assert.Equal(EngineNodeHealth.Missing, await HealthAsync(f, node));
    }

    [Fact]
    public async Task Node_silent_before_the_gap_is_not_revived()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync();
        await SweepAsync(f);
        await SetHeartbeatAsync(f, node, 61);
        Assert.True(await SweepAsync(f, node)); Assert.Equal(EngineNodeHealth.Missing, await HealthAsync(f, node));
        // Silent for 68 s before Control stopped observing.
        await InterruptAsync(f, node, heartbeatSeconds: 130, observedSeconds: 62);
        Assert.False(await SweepAsync(f, node)); Assert.Equal(EngineNodeHealth.Missing, await HealthAsync(f, node));
    }

    [Fact]
    public async Task Missing_node_keeps_its_copy_until_another_node_takes_the_build()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var first = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(first))); Assert.True(await f.PublishAsync(build));
        var held = (await f.SnapshotAsync(first)).Search.Select(x => x.AssignmentRevision).ToArray();
        await SetHeartbeatAsync(f, first, 61);
        Assert.True(await SweepAsync(f, first)); Assert.Equal(EngineNodeHealth.Missing, await HealthAsync(f, first));
        Assert.False(await f.ReconcileAsync(build));
        Assert.Equal(held, (await f.SnapshotAsync(first)).Search.Select(x => x.AssignmentRevision).ToArray());
        await using (var db = f.Forge.Identity.TenantDb())
            Assert.Equal(ReconciliationOutcome.Unavailable,
                (await db.RepositoryReconciliations.SingleAsync(TestContext.Current.CancellationToken)).Outcome);
        var second = await f.RegisterSearchAsync("dev-search-2");
        Assert.True(await f.ReconcileAsync(build));
        Assert.Empty((await f.SnapshotAsync(first)).Search); Assert.Equal(2, (await f.SnapshotAsync(second)).Search.Count);
    }

    [Fact]
    public async Task Revoked_node_loses_its_copy_at_once()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build);
        await using (var db = f.Forge.Identity.SystemDb())
        {
            var now = await FleetDatabaseClock.ReadAsync(db, TestContext.Current.CancellationToken);
            Assert.Equal(1, await db.EngineNodes.IgnoreQueryFilters().Where(x => x.NodeId == node.Node.NodeId)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.RevokedBefore, now), TestContext.Current.CancellationToken));
        }
        Assert.True(await f.ReconcileAsync(build));
        await using var check = f.Forge.Identity.SystemDb();
        Assert.False(await check.DesiredPlacements.IgnoreQueryFilters().AnyAsync(x => x.NodeId == node.Node.NodeId, TestContext.Current.CancellationToken));
    }

    // One sweep: records the observation window, then assesses the node when given. Returns whether the node changed.
    private static async Task<bool> SweepAsync(ServingFixture f, RegisterNodeRequest? node = null)
    {
        await f.Control.Destination.InvokeSystemAsync(new ScanNodeHealth(), cancellationToken: TestContext.Current.CancellationToken);
        return node is not null && await f.Control.Destination.InvokeSystemAsync(new AssessNodeHealth { NodeId = node.Node.NodeId }, cancellationToken: TestContext.Current.CancellationToken);
    }

    private static async Task SetHeartbeatAsync(ServingFixture f, RegisterNodeRequest node, int seconds)
    {
        await using var db = f.Forge.Identity.SystemDb();
        var now = await FleetDatabaseClock.ReadAsync(db, TestContext.Current.CancellationToken);
        Assert.Equal(1, await db.EngineNodes.IgnoreQueryFilters().Where(x => x.NodeId == node.Node.NodeId)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.LastHeartbeatAt, now.AddSeconds(-seconds)), TestContext.Current.CancellationToken));
    }

    // The node's last heartbeat and Control's last sweep, both in the past.
    private static async Task InterruptAsync(ServingFixture f, RegisterNodeRequest node, int heartbeatSeconds, int observedSeconds)
    {
        await SetHeartbeatAsync(f, node, heartbeatSeconds);
        await using var db = f.Forge.Identity.SystemDb();
        var observed = (await FleetDatabaseClock.ReadAsync(db, TestContext.Current.CancellationToken)).AddSeconds(-observedSeconds);
        Assert.Equal(1, await db.FleetObservations.IgnoreQueryFilters().ExecuteUpdateAsync(u => u.SetProperty(x => x.ObservedUntil, observed)
            .SetProperty(x => x.GapStartedAt, observed).SetProperty(x => x.ObservingSince, observed), TestContext.Current.CancellationToken));
    }

    private static async Task<bool> RoutableAsync(ServingFixture f, RegisterNodeRequest node)
    {
        await using var db = f.Forge.Identity.SystemDb();
        return (await db.EngineNodes.IgnoreQueryFilters().SingleAsync(x => x.NodeId == node.Node.NodeId, TestContext.Current.CancellationToken)).Routable;
    }

    private static async Task<EngineNodeHealth> HealthAsync(ServingFixture f, RegisterNodeRequest node)
    {
        await using var db = f.Forge.Identity.SystemDb();
        return (await db.EngineNodes.IgnoreQueryFilters().SingleAsync(x => x.NodeId == node.Node.NodeId, TestContext.Current.CancellationToken)).Health;
    }

    // Manifest revision and every desired placement with its assignment revision. Node authority is left out: routability changes advance it.
    private static async Task<string> StateAsync(ServingFixture f, RegisterNodeRequest node)
    {
        await using var db = f.Forge.Identity.SystemDb();
        var manifest = (await db.NodeManifests.IgnoreQueryFilters().SingleAsync(x => x.NodeId == node.Node.NodeId, TestContext.Current.CancellationToken)).Revision;
        var placements = await db.DesiredPlacements.IgnoreQueryFilters().OrderBy(x => x.BuildId).ThenBy(x => x.Kind).ThenBy(x => x.Ordinal)
            .Select(x => $"{x.NodeId}/{x.BuildId}/{x.Kind}/{x.Ordinal}@{x.AssignmentRevision}").ToArrayAsync(TestContext.Current.CancellationToken);
        return $"{manifest} {string.Join(',', placements)}";
    }
}
