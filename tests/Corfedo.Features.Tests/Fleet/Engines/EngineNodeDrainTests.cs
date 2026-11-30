using System.Text.Json;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Data.Entities.System;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Fleet;
using Corfedo.Features.Fleet.Nodes;
using Corfedo.Features.Fleet.Serving;
using Corfedo.Features.Fleet.NodeChanges;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Fleet.Engines;

/// <summary>
/// The operator's drain of a search node: the node keeps serving its copies and receives no new ones, each copy is placed on another node
/// beside the replica count, and the draining node keeps its copies until its heartbeat is older than the timeout plus grace. The state
/// stays through restarts until the operator resumes the node, or until a process registers under the node's ID after the previous one
/// stopped keeping its copies. Drain and resume request the node's change job, which wakes the reconciliation, and write no node change for
/// Gateways. Each change of the state by the operator records one audit entry.
/// </summary>
[Trait("Category", "Integration")]
public sealed class EngineNodeDrainTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Drain, then removal. The drained node's ID sorts after every other node's, so its copy is planned after the counted ones. The
    // repository's ready copies never fall below the replica count: the replacement is ready before the node is safe to remove, and the
    // drained node's copy stays beside the replica count until the node is gone.
    [Theory]
    [InlineData(1)][InlineData(2)]
    public async Task Drained_node_keeps_its_copy_until_it_is_gone_and_the_replacement_is_ready_first(int replicas)
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        if (replicas != 1) await ConfigureAsync(f, replicas);
        var staying = new List<RegisterNodeRequest>();
        for (var i = 1; i < replicas; i++) staying.Add(await f.RegisterSearchAsync("dev-search-a" + i));
        var drained = await f.RegisterSearchAsync("dev-search-z"); var id = drained.Node.NodeId;
        var build = await f.AcceptAsync(); Assert.True(await f.ReconcileAsync(build));
        foreach (var node in staying.Append(drained)) await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        Assert.True(await f.PublishAsync(build));
        var held = await PlacementsAsync(f, drained); Assert.NotEmpty(held);
        var spare = await f.RegisterSearchAsync("dev-search-b");
        Assert.False(await f.ReconcileAsync(build)); Assert.Empty(await PlacementsAsync(f, spare));
        Assert.False((await f.Control.StatusAsync(id)).SafeToRemove);

        var before = await NodeAsync(f, drained); var changes = await NodeChangesAsync(f, drained);
        await f.Forge.Jobs.ClearAsync(NodeChangeWork.Definition, Ct);
        var status = await f.Control.DrainAsync(id);
        Assert.Equal((EngineNodeState.Draining, false), (status.State, status.SafeToRemove));
        var draining = await NodeAsync(f, drained);
        Assert.True(draining.Routable); Assert.Null(draining.StoppedAt);
        // The drain wakes the reconciliation through the node's change job; Gateways receive no node change.
        Assert.Equal(1, await ChangeJobsAsync(f, drained));
        Assert.Equal(before.AuthorityRevision, draining.AuthorityRevision); Assert.Equal(changes, await NodeChangesAsync(f, drained));

        // The replacement is placed while the draining node keeps its copy, which still counts as ready.
        Assert.True(await f.ReconcileAsync(build));
        Assert.Equal(held, await PlacementsAsync(f, drained)); Assert.Equal(held.Length, (await f.SnapshotAsync(spare)).Search.Count);
        Assert.Equal(replicas, (await EvaluationAsync(f)).ServingReadyReplicaCount);
        Assert.False((await f.Control.StatusAsync(id)).SafeToRemove);

        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(spare))); await f.ReconcileAsync(build);
        var replaced = await EvaluationAsync(f);
        Assert.Equal((ReconciliationOutcome.Converged, replicas + 1), (replaced.Outcome, replaced.ServingReadyReplicaCount));
        Assert.Equal(held, await PlacementsAsync(f, drained)); Assert.True((await NodeAsync(f, drained)).Routable);
        Assert.True((await f.Control.StatusAsync(id)).SafeToRemove);

        // The pod is removed: its copy stays while its last heartbeat is within the timeout plus grace and is dropped after it.
        Assert.Equal(LifecycleDecision.Accepted, await StopAsync(f, drained));
        await f.ReconcileAsync(build); Assert.Equal(held, await PlacementsAsync(f, drained));
        Assert.Equal(replicas, (await EvaluationAsync(f)).ServingReadyReplicaCount);
        await SetHeartbeatAsync(f, drained, 31);
        await f.ReconcileAsync(build); Assert.Equal(held, await PlacementsAsync(f, drained));
        await SetHeartbeatAsync(f, drained, 61);
        Assert.True(await f.ReconcileAsync(build)); Assert.Empty(await PlacementsAsync(f, drained));
        var gone = await EvaluationAsync(f);
        Assert.Equal((ReconciliationOutcome.Converged, replicas), (gone.Outcome, gone.ServingReadyReplicaCount));
        var removed = await f.Control.StatusAsync(id);
        Assert.Equal((EngineNodeState.Draining, true), (removed.State, removed.SafeToRemove));
    }

    // No other node, then a node without room: the copies stay on the draining node and keep serving, the repository's stored evaluation
    // and the serving status name the reason, and the node is not safe to remove. A repeated drain changes nothing.
    [Fact]
    public async Task Draining_node_keeps_its_copies_while_no_other_node_has_room_and_the_serving_status_names_the_reason()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        var id = node.Node.NodeId;
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node))); Assert.True(await f.PublishAsync(build));
        var held = await PlacementsAsync(f, node);
        Assert.False((await f.Control.DrainAsync(id)).SafeToRemove);
        await f.Forge.Jobs.ClearAsync(NodeChangeWork.Definition, Ct);
        var repeated = await f.Control.DrainAsync(id);
        Assert.Equal((EngineNodeState.Draining, false), (repeated.State, repeated.SafeToRemove));
        Assert.Equal(0, await ChangeJobsAsync(f, node));

        Assert.False(await f.ReconcileAsync(build)); Assert.Equal(held, await PlacementsAsync(f, node));
        var alone = await EvaluationAsync(f);
        Assert.Equal((ReconciliationOutcome.WaitingForCapacity, PlacementWaitingReason.Nodes, 0, 1),
            (alone.Outcome, alone.WaitingReason, alone.EligibleNodeCount, alone.ServingReadyReplicaCount));

        var full = await f.RegisterSearchAsync("dev-search-2", diskBytes: 1);
        Assert.False(await f.ReconcileAsync(build));
        Assert.Equal(held, await PlacementsAsync(f, node)); Assert.Empty(await PlacementsAsync(f, full));
        var crowded = await EvaluationAsync(f);
        Assert.Equal((ReconciliationOutcome.WaitingForCapacity, PlacementWaitingReason.Bytes, 1, 1),
            (crowded.Outcome, crowded.WaitingReason, crowded.EligibleNodeCount, crowded.ServingReadyReplicaCount));
        // The operator's serving status binds the system scope to the tenant.
        await using (var db = new Corfedo.Data.Context.CorfedoDbContext(Corfedo.Data.DesignTime.ProductDatabaseOptions.Create(f.Forge.Identity.Database.ConnectionString),
            new() { Kind = Corfedo.Data.Execution.DatabaseAccessKind.System, TenantId = f.Tenant }))
        {
            var report = await new ReadServingStatusHandler(db).Handle(new() { TenantId = f.Tenant, RepositoryId = f.RepositoryId }, Ct);
            var stored = JsonSerializer.SerializeToNode(report.StoredEvaluation)!;
            Assert.Equal((int)PlacementWaitingReason.Bytes, stored["WaitingReason"]!.GetValue<int>());
            Assert.Equal((int)ReconciliationOutcome.WaitingForCapacity, stored["Outcome"]!.GetValue<int>());
        }
        Assert.True((await NodeAsync(f, node)).Routable);
        Assert.False((await f.Control.StatusAsync(id)).SafeToRemove);
    }

    // The draining pod restarts before its removal: the new incarnation stays draining, receives the same placements, is routable again
    // after its report, and a build accepted meanwhile is not placed on it.
    [Fact]
    public async Task Draining_node_that_restarts_stays_draining_serves_again_after_its_report_and_receives_nothing_new()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var first = await f.AcceptAsync();
        var id = node.Node.NodeId;
        await f.ReconcileAsync(first); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node))); Assert.True(await f.PublishAsync(first));
        var held = await PlacementsAsync(f, node);
        await f.Control.DrainAsync(id);
        Assert.Equal(LifecycleDecision.Accepted, await StopAsync(f, node));
        var stopped = await NodeAsync(f, node);
        Assert.Equal((EngineNodeState.Draining, false), (stopped.State, stopped.Routable)); Assert.NotNull(stopped.StoppedAt);

        var next = await f.RegisterSearchAsync();
        var registered = await NodeAsync(f, node);
        Assert.Equal((EngineNodeState.Draining, false), (registered.State, registered.Routable)); Assert.Null(registered.StoppedAt);
        Assert.False(await f.ReconcileAsync(first)); Assert.Equal(held, await PlacementsAsync(f, node));
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(next)));
        Assert.True((await NodeAsync(f, node)).Routable);
        await f.ReconcileAsync(first); Assert.Equal(1, (await EvaluationAsync(f)).ServingReadyReplicaCount);

        var second = await f.AcceptAsync();
        Assert.False(await f.ReconcileAsync(second)); Assert.Equal(held, await PlacementsAsync(f, node));
        var waiting = await EvaluationAsync(f);
        Assert.Equal((ReconciliationOutcome.WaitingForCapacity, 0, 1, 0),
            (waiting.Outcome, waiting.EligibleNodeCount, waiting.ServingReadyReplicaCount, waiting.TargetReadyReplicaCount));
    }

    // A later scale-up reuses the name of a drained and removed pod. The previous process no longer keeps its copies, so the node becomes
    // active with the new one and receives copies without a resume; no operator's entry is recorded.
    [Fact]
    public async Task New_process_under_a_drained_and_removed_nodes_id_makes_the_node_active_and_receives_copies()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var old = await f.RegisterSearchAsync(); var id = old.Node.NodeId;
        var status = await f.Control.DrainAsync(id);
        Assert.Equal((EngineNodeState.Draining, true), (status.State, status.SafeToRemove));
        Assert.Equal(LifecycleDecision.Accepted, await StopAsync(f, old));
        await SetHeartbeatAsync(f, old, 61);
        var build = await f.AcceptAsync();

        var next = await f.RegisterSearchAsync();
        Assert.Equal(EngineNodeState.Active, (await NodeAsync(f, next)).State);
        Assert.True(await f.ReconcileAsync(build)); Assert.NotEmpty(await PlacementsAsync(f, next));
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(next)));
        Assert.True((await NodeAsync(f, next)).Routable);
        Assert.Equal((1, 0), (await AuditEntriesAsync(f, "engine.node.drain"), await AuditEntriesAsync(f, "engine.node.resume")));
    }

    // The draining pod's process returns while the previous one still keeps its copies: its heartbeat is older than the timeout but within
    // the timeout plus grace, or older than both only by time Control did not observe. The node stays draining and receives no new copies
    // until the operator resumes it. A repeated resume changes nothing.
    [Theory]
    [InlineData(false)][InlineData(true)]
    public async Task New_process_while_the_previous_one_keeps_its_copies_stays_draining_until_resume(bool unobserved)
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var old = await f.RegisterSearchAsync(); var id = old.Node.NodeId;
        await f.Control.DrainAsync(id);
        Assert.Equal(LifecycleDecision.Accepted, await StopAsync(f, old));
        var build = await f.AcceptAsync();
        if (unobserved) await InterruptAsync(f, old, heartbeatSeconds: 64, observedSeconds: 62);
        else await SetHeartbeatAsync(f, old, 31);

        var next = await f.RegisterSearchAsync();
        Assert.Equal(EngineNodeState.Draining, (await NodeAsync(f, next)).State);
        Assert.False(await f.ReconcileAsync(build)); Assert.Empty(await PlacementsAsync(f, next));

        var before = await NodeAsync(f, next); var changes = await NodeChangesAsync(f, next);
        await f.Forge.Jobs.ClearAsync(NodeChangeWork.Definition, Ct);
        Assert.Equal(EngineNodeState.Active, (await f.Control.ResumeAsync(id)).State);
        Assert.Equal(1, await ChangeJobsAsync(f, next));
        Assert.Equal(before.AuthorityRevision, (await NodeAsync(f, next)).AuthorityRevision); Assert.Equal(changes, await NodeChangesAsync(f, next));
        await f.Forge.Jobs.ClearAsync(NodeChangeWork.Definition, Ct);
        Assert.Equal(EngineNodeState.Active, (await f.Control.ResumeAsync(id)).State);
        Assert.Equal(0, await ChangeJobsAsync(f, next));
        Assert.True(await f.ReconcileAsync(build)); Assert.NotEmpty(await PlacementsAsync(f, next));
    }

    // A new process of an active node leaves it active, whether or not the previous process still keeps its copies.
    [Theory]
    [InlineData(31)][InlineData(61)]
    public async Task New_process_of_an_active_node_leaves_it_active(int seconds)
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var old = await f.RegisterSearchAsync();
        Assert.Equal(LifecycleDecision.Accepted, await StopAsync(f, old));
        await SetHeartbeatAsync(f, old, seconds);

        var next = await f.RegisterSearchAsync();
        Assert.Equal(EngineNodeState.Active, (await NodeAsync(f, next)).State);
        Assert.Equal((0, 0), (await AuditEntriesAsync(f, "engine.node.drain"), await AuditEntriesAsync(f, "engine.node.resume")));
    }

    // Revocation wins over the drain: the node keeps its state, is not routable and loses its copies at the next reconciliation.
    [Fact]
    public async Task Draining_node_that_is_revoked_loses_routability_and_its_copies()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        var id = node.Node.NodeId;
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node))); Assert.True(await f.PublishAsync(build));
        await f.Control.DrainAsync(id);
        Assert.False(await f.ReconcileAsync(build)); Assert.NotEmpty(await PlacementsAsync(f, node));

        var revoked = await f.Control.RevokeAsync(id);
        Assert.Equal((EngineNodeState.Draining, false), (revoked.State, revoked.Admitted));
        Assert.False((await NodeAsync(f, node)).Routable);
        Assert.True(await f.ReconcileAsync(build)); Assert.Empty(await PlacementsAsync(f, node));
        var lost = await EvaluationAsync(f);
        Assert.Equal((ReconciliationOutcome.Unavailable, 0), (lost.Outcome, lost.ServingReadyReplicaCount));
        await f.SweepAsync();
        Assert.False((await NodeAsync(f, node)).Routable);
    }

    // A ready copy on a draining node counts for a cutover as it does for the repository's status: the build is published on it, and the
    // node is not safe to remove while no other node holds the build.
    [Fact]
    public async Task Ready_copy_on_a_draining_node_publishes_its_build()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        await f.Control.DrainAsync(node.Node.NodeId);
        Assert.True(await f.PublishAsync(build));
        Assert.False((await f.Control.StatusAsync(node.Node.NodeId)).SafeToRemove);
    }

    // A copy on another draining node is leaving too, so it does not make a node safe to remove.
    [Fact]
    public async Task Copy_on_another_draining_node_does_not_make_a_node_safe_to_remove()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); await ConfigureAsync(f, 2);
        var nodes = new[] { await f.RegisterSearchAsync("dev-search-a"), await f.RegisterSearchAsync("dev-search-b") };
        var build = await f.AcceptAsync(); Assert.True(await f.ReconcileAsync(build));
        foreach (var node in nodes) await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        Assert.True(await f.PublishAsync(build));
        var spare = await f.RegisterSearchAsync("dev-search-c");
        foreach (var node in nodes) await f.Control.DrainAsync(node.Node.NodeId);
        Assert.True(await f.ReconcileAsync(build));
        await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(spare))); await f.ReconcileAsync(build);

        Assert.Equal(3, (await EvaluationAsync(f)).ServingReadyReplicaCount);
        foreach (var node in nodes) Assert.False((await f.Control.StatusAsync(node.Node.NodeId)).SafeToRemove);
    }

    // A replacement reports its copy ready before Control has assessed its node as routable. Gateways do not route to it until then, so
    // the draining node is not safe to remove although the copy counts as ready.
    [Fact]
    public async Task Node_is_not_safe_to_remove_while_its_ready_replacement_is_not_routable()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync("dev-search-a");
        var id = node.Node.NodeId; var build = await f.AcceptAsync();
        await f.ReconcileAsync(build); await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node))); Assert.True(await f.PublishAsync(build));
        var spare = await f.RegisterSearchAsync("dev-search-b");
        await f.Control.DrainAsync(id); Assert.True(await f.ReconcileAsync(build));

        var report = ServingFixture.Ready(await f.SnapshotAsync(spare));
        Assert.True((await f.Client.ReportReadinessAsync(report, f.Headers(spare.Node.NodeId), cancellationToken: Ct)).IncarnationAccepted);
        await f.ReconcileAsync(build);
        Assert.Equal(2, (await EvaluationAsync(f)).ServingReadyReplicaCount);
        Assert.False((await NodeAsync(f, spare)).Routable);
        Assert.False((await f.Control.StatusAsync(id)).SafeToRemove);

        await f.SweepAsync();
        Assert.True((await NodeAsync(f, spare)).Routable);
        Assert.True((await f.Control.StatusAsync(id)).SafeToRemove);
    }

    // The drained nodes restart and are resumed before their copies are loaded again. The repository then has more copies than the
    // replica count, and the ready replacements are the ones kept, although the resumed nodes' IDs sort first.
    [Theory]
    [InlineData(1)][InlineData(2)]
    public async Task Resumed_nodes_that_restarted_do_not_displace_the_ready_replacements(int replicas)
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        if (replicas != 1) await ConfigureAsync(f, replicas);
        var drained = new List<RegisterNodeRequest>();
        for (var i = 0; i < replicas; i++) drained.Add(await f.RegisterSearchAsync("dev-search-a" + i));
        var build = await f.AcceptAsync(); Assert.True(await f.ReconcileAsync(build));
        foreach (var node in drained) await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(node)));
        Assert.True(await f.PublishAsync(build));
        var spares = new List<RegisterNodeRequest>();
        for (var i = 0; i < replicas; i++) spares.Add(await f.RegisterSearchAsync("dev-search-b" + i));
        foreach (var node in drained) await f.Control.DrainAsync(node.Node.NodeId);
        Assert.True(await f.ReconcileAsync(build));
        foreach (var spare in spares) await f.ReportAsync(ServingFixture.Ready(await f.SnapshotAsync(spare)));
        await f.ReconcileAsync(build);
        Assert.Equal(2 * replicas, (await EvaluationAsync(f)).ServingReadyReplicaCount);
        var replacements = new List<string[]>();
        foreach (var spare in spares) replacements.Add(await PlacementsAsync(f, spare));
        Assert.All(replacements, Assert.NotEmpty);

        foreach (var node in drained)
        {
            Assert.Equal(LifecycleDecision.Accepted, await StopAsync(f, node));
            await f.RegisterSearchAsync(node.Node.NodeId);
            Assert.Equal(EngineNodeState.Active, (await f.Control.ResumeAsync(node.Node.NodeId)).State);
            Assert.NotEmpty(await PlacementsAsync(f, node));
        }
        Assert.True(await f.ReconcileAsync(build));
        for (var i = 0; i < replicas; i++) Assert.Equal(replacements[i], await PlacementsAsync(f, spares[i]));
        foreach (var node in drained) Assert.Empty(await PlacementsAsync(f, node));
        var kept = await EvaluationAsync(f);
        Assert.Equal((ReconciliationOutcome.Converged, replicas), (kept.Outcome, kept.ServingReadyReplicaCount));
    }

    // A drain and a resume each record one entry of the operator's command with the node as its subject. A repeated drain or resume
    // records none.
    [Fact]
    public async Task Drain_and_resume_record_one_audit_entry_each_and_a_repeated_command_records_none()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register); var node = await f.RegisterSearchAsync(); var id = node.Node.NodeId;
        async Task<AuditEvent[]> EntriesAsync(string action)
        {
            await using var db = f.Forge.Identity.SystemDb();
            return await db.AuditEvents.AsNoTracking().Where(x => x.Action == action).ToArrayAsync(Ct);
        }

        await f.Control.DrainAsync(id);
        var drained = Assert.Single(await EntriesAsync("engine.node.drain"));
        Assert.Equal((AuditObjectKind.Node, id, AuditSourceKind.Operator, "engine-node drain"),
            (drained.SubjectKind, drained.SubjectKey, drained.Source, drained.SourceName));
        Assert.Null(drained.TenantId); Assert.Null(drained.Detail);
        await f.Control.DrainAsync(id);
        Assert.Single(await EntriesAsync("engine.node.drain")); Assert.Empty(await EntriesAsync("engine.node.resume"));

        await f.Control.ResumeAsync(id);
        var resumed = Assert.Single(await EntriesAsync("engine.node.resume"));
        Assert.Equal((AuditObjectKind.Node, id, AuditSourceKind.Operator, "engine-node resume", drained.ActorId),
            (resumed.SubjectKind, resumed.SubjectKey, resumed.Source, resumed.SourceName, resumed.ActorId));
        Assert.True(resumed.CreatedAt > drained.CreatedAt);
        await f.Control.ResumeAsync(id);
        Assert.Single(await EntriesAsync("engine.node.resume")); Assert.Single(await EntriesAsync("engine.node.drain"));
    }

    [Fact]
    public async Task Drain_and_resume_refuse_an_indexer_and_a_node_that_never_registered()
    {
        await using var f = await ServingFixture.CreateAsync(TestOperations.Register);
        var indexer = EngineControlFixture.Registration().Node.NodeId;
        async Task<EngineNode> IndexerAsync()
        {
            await using var db = f.Forge.Identity.SystemDb();
            return await db.EngineNodes.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.NodeId == indexer, Ct);
        }
        var before = await IndexerAsync(); Assert.Equal(EngineNodeRole.Indexer, before.Role);
        foreach (var change in new Func<string, Task<EngineNodeStatus>>[] { f.Control.DrainAsync, f.Control.ResumeAsync })
        {
            var refused = await Assert.ThrowsAsync<OperationFailure>(() => change(indexer));
            Assert.Equal(FailureCode.InvalidArgument, refused.Code); Assert.Contains("indexer", refused.Message);
            var unknown = await Assert.ThrowsAsync<OperationFailure>(() => change("never-registered"));
            Assert.Equal(FailureCode.NotFound, unknown.Code); Assert.Contains("never registered", unknown.Message);
        }
        var after = await IndexerAsync();
        Assert.Equal((EngineNodeState.Active, before.AuthorityRevision), (after.State, after.AuthorityRevision));
        Assert.Null((await f.Control.StatusAsync(indexer)).SafeToRemove);
        await using var check = f.Forge.Identity.SystemDb();
        Assert.False(await check.EngineNodes.IgnoreQueryFilters().AnyAsync(x => x.NodeId == "never-registered", Ct));
        Assert.False(await check.AuditEvents.AnyAsync(x => x.Action == "engine.node.drain" || x.Action == "engine.node.resume", Ct));
    }

    private static async Task ConfigureAsync(ServingFixture f, int replicas)
    {
        await using var db = f.Forge.Identity.SystemDb(); var revision = (await db.ServingPolicies.AsNoTracking().SingleAsync(Ct)).Revision;
        await f.ServingPolicy(db).RunAsync(new() { ExpectedRevision = revision, ReplicaCount = replicas, RetentionSeconds = 300 }, Ct);
    }

    private static async Task<LifecycleDecision> StopAsync(ServingFixture f, RegisterNodeRequest node) =>
        (await f.Control.Client.StopNodeAsync(new() { Node = node.Node }, f.Headers(node.Node.NodeId), cancellationToken: Ct)).Decision;

    private static async Task<EngineNode> NodeAsync(ServingFixture f, RegisterNodeRequest node)
    {
        await using var db = f.Forge.Identity.SystemDb();
        return await db.EngineNodes.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.NodeId == node.Node.NodeId, Ct);
    }

    // The node's desired placements with their assignment revisions.
    private static async Task<string[]> PlacementsAsync(ServingFixture f, RegisterNodeRequest node)
    {
        await using var db = f.Forge.Identity.SystemDb();
        return await db.DesiredPlacements.IgnoreQueryFilters().Where(x => x.NodeId == node.Node.NodeId).OrderBy(x => x.BuildId).ThenBy(x => x.Ordinal)
            .Select(x => $"{x.BuildId}/{x.Kind}/{x.Ordinal}@{x.AssignmentRevision}").ToArrayAsync(Ct);
    }

    private static async Task<int> NodeChangesAsync(ServingFixture f, RegisterNodeRequest node)
    {
        await using var db = f.Forge.Identity.SystemDb();
        return await db.ChangeFeed.IgnoreQueryFilters().CountAsync(x => x.Kind == ChangeKind.Node && x.Key == node.Node.NodeId, Ct);
    }

    // The node's outstanding change jobs. Control's job wakes the reconciliation of the node's repositories and of those waiting for capacity.
    private static async Task<int> ChangeJobsAsync(ServingFixture f, RegisterNodeRequest node) =>
        (await f.Forge.Jobs.OutstandingAsync(NodeChangeWork.Definition, Ct)).Count(x => x.SubjectId == node.Node.NodeId);

    // The stored evaluation of the fixture repository, which the serving status reports.
    private static async Task<RepositoryReconciliation> EvaluationAsync(ServingFixture f)
    {
        await using var db = f.Forge.Identity.TenantDb();
        return await db.RepositoryReconciliations.AsNoTracking().SingleAsync(Ct);
    }

    private static async Task<int> AuditEntriesAsync(ServingFixture f, string action)
    {
        await using var db = f.Forge.Identity.SystemDb();
        return await db.AuditEvents.AsNoTracking().CountAsync(x => x.Action == action, Ct);
    }

    // Moves the node's last heartbeat and the end of Control's observation into the past without a sweep, so the time since the
    // observation ended counts as unobserved.
    private static async Task InterruptAsync(ServingFixture f, RegisterNodeRequest node, int heartbeatSeconds, int observedSeconds)
    {
        await using var db = f.Forge.Identity.SystemDb();
        var now = await FleetDatabaseClock.ReadAsync(db, Ct); var observed = now.AddSeconds(-observedSeconds);
        Assert.Equal(1, await db.EngineNodes.IgnoreQueryFilters().Where(x => x.NodeId == node.Node.NodeId)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.LastHeartbeatAt, now.AddSeconds(-heartbeatSeconds)), Ct));
        Assert.Equal(1, await db.FleetObservations.IgnoreQueryFilters().ExecuteUpdateAsync(u => u.SetProperty(x => x.ObservedUntil, observed)
            .SetProperty(x => x.GapStartedAt, observed).SetProperty(x => x.ObservingSince, observed), Ct));
    }

    // Moves the node's last heartbeat into the past and runs one health sweep.
    private static async Task SetHeartbeatAsync(ServingFixture f, RegisterNodeRequest node, int seconds)
    {
        await using (var db = f.Forge.Identity.SystemDb())
        {
            var now = await FleetDatabaseClock.ReadAsync(db, Ct);
            Assert.Equal(1, await db.EngineNodes.IgnoreQueryFilters().Where(x => x.NodeId == node.Node.NodeId)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.LastHeartbeatAt, now.AddSeconds(-seconds)), Ct));
        }
        await f.SweepAsync();
    }
}
