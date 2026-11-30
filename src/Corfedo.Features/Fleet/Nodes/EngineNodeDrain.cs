using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Features.Engine;
using Corfedo.Features.Fleet.NodeChanges;
using Corfedo.Runtime.Audit;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Fleet.Nodes;

/// <summary>
/// Prepares a search node for removal (<c>engine-node drain</c>): sets its state to <see cref="EngineNodeState.Draining"/> and requests the
/// node's change job, which wakes the reconciliation of the affected repositories. The node keeps serving its copies and receives no new
/// ones, and Control places each of its copies on another node. The state stays through restarts of the node until
/// <see cref="ResumeEngineNode"/>, or until a process registers under the node's ID after the previous one stopped keeping its copies
/// (<see cref="FleetPolicy.Retain"/>), which makes the node active again. The drain is audited; draining a draining node changes and records nothing. An indexer and a node that
/// never registered are refused.
/// </summary>
[Operation("fleet.engine_node.drain", PlatformRole.Operator)]
public sealed record DrainEngineNode : IInstallationOperation<EngineNodeStatus>
{
    public required string NodeId { get; init; }
}

/// <summary>
/// Cancels a drain (<c>engine-node resume</c>): sets a search node's state to <see cref="EngineNodeState.Active"/> and requests the node's
/// change job, so the node receives copies again and its copies count towards the replica count. The resume is audited; resuming an active
/// node changes and records nothing.
/// </summary>
[Operation("fleet.engine_node.resume", PlatformRole.Operator)]
public sealed record ResumeEngineNode : IInstallationOperation<EngineNodeStatus>
{
    public required string NodeId { get; init; }
}

public sealed class DrainEngineNodeHandler(CorfedoDbContext db, FleetPolicy policy, JobOperations jobs, AuditLog audit) : IOperationHandler<DrainEngineNode, EngineNodeStatus>
{
    public async ValueTask<EngineNodeStatus> Handle(DrainEngineNode request, CancellationToken ct) =>
        await EngineNodeRemoval.SetStateAsync(db, policy, jobs, audit, request.NodeId, EngineNodeState.Draining, ct);
}

public sealed class ResumeEngineNodeHandler(CorfedoDbContext db, FleetPolicy policy, JobOperations jobs, AuditLog audit) : IOperationHandler<ResumeEngineNode, EngineNodeStatus>
{
    public async ValueTask<EngineNodeStatus> Handle(ResumeEngineNode request, CancellationToken ct) =>
        await EngineNodeRemoval.SetStateAsync(db, policy, jobs, audit, request.NodeId, EngineNodeState.Active, ct);
}

internal static class EngineNodeRemoval
{
    /// <summary>
    /// Writes the operator's state of a search node under the node lock and returns the node's status. The state decides only which nodes
    /// receive copies, so the write requests the node's change job without a change feed row: Gateways route by the node as before and
    /// recapture nothing. The same transaction records the audit entry of the command. A node already in <paramref name="state"/> is left
    /// as it is, without a request or an entry.
    /// </summary>
    public static async Task<EngineNodeStatus> SetStateAsync(CorfedoDbContext db, FleetPolicy policy, JobOperations jobs, AuditLog audit,
        string nodeId, EngineNodeState state, CancellationToken ct)
    {
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '2s'", ct);
            await EngineNodes.LockAsync(db, nodeId, ct);
            var node = await db.EngineNodes.SingleOrDefaultAsync(x => x.NodeId == nodeId, ct) ?? throw EngineNodeStatus.NeverRegistered();
            if (node.Role != EngineNodeRole.Search)
                throw new OperationFailure(FailureCode.InvalidArgument, "Only a search node is drained or resumed; this engine node is an indexer, which holds no copies.");
            if (node.State != state)
            {
                node.State = state;
                await NodeChangeWork.RequestAsync(db, jobs, node.NodeId, ct);
                var (command, action) = state == EngineNodeState.Draining
                    ? ("engine-node drain", AuditActions.EngineNodeDrained) : ("engine-node resume", AuditActions.EngineNodeResumed);
                audit.Append(db, AuditSource.Operator(await audit.SystemActorAsync(db, ct), command),
                    action.For(AuditRef.Node(node.NodeId)).WithTime(await FleetDatabaseClock.ReadAsync(db, ct)));
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
            }
        }
        return await EngineNodeStatus.ReadAsync(db, policy, nodeId, ct);
    }

    /// <summary>
    /// Whether every build with a shard placement on <paramref name="node"/> has the serving policy's replica count of ready copies on
    /// other nodes that Gateways route to. A copy counts when its node is admitted, active and serves the build, the node's stored
    /// routability is set and <see cref="FleetPolicy.Routable"/> still holds, and the copy is ready (<see cref="FleetTransitions.Ready"/>).
    /// A ready copy on a node Control has not assessed as routable yet does not count, and neither does a copy on another draining node,
    /// because that node is leaving too. Reads in the caller's transaction.
    /// </summary>
    public static async Task<bool> SafeAsync(CorfedoDbContext db, FleetPolicy policy, EngineNode node, CancellationToken ct)
    {
        var builds = await db.AcrossTenants(db.DesiredPlacements).AsNoTracking()
            .Where(x => x.NodeId == node.NodeId && x.Kind == IndexArtifactKind.Shard).Select(x => x.BuildId).Distinct().ToArrayAsync(ct);
        if (builds.Length == 0) return true;
        var replicas = (await db.ServingPolicies.AsNoTracking().SingleAsync(ct)).ReplicaCount;
        var now = await FleetDatabaseClock.ReadAsync(db, ct);
        var window = await FleetObservationWindow.ReadAsync(db, policy, now, ct);
        foreach (var page in builds.Chunk(256))
        {
            var desired = (await db.AcrossTenants(db.DesiredPlacements).AsNoTracking()
                .Where(x => page.Contains(x.BuildId) && x.Kind == IndexArtifactKind.Shard && x.NodeId != node.NodeId).ToArrayAsync(ct)).ToLookup(x => x.BuildId);
            var observed = (await db.AcrossTenants(db.ObservedPlacements).AsNoTracking()
                .Where(x => page.Contains(x.BuildId) && x.NodeId != node.NodeId).ToArrayAsync(ct)).ToLookup(x => x.BuildId);
            var shards = (await db.AcrossTenants(db.IndexArtifacts).AsNoTracking()
                .Where(x => page.Contains(x.BuildId) && x.Kind == IndexArtifactKind.Shard).ToArrayAsync(ct)).ToLookup(x => x.BuildId);
            var ids = desired.SelectMany(x => x).Select(x => x.NodeId).Distinct().ToArray();
            var others = await EngineNodeFences.AdmittedNodes(db).Select(x => x.Node).AsNoTracking()
                .Where(x => ids.Contains(x.NodeId) && x.State == EngineNodeState.Active).ToDictionaryAsync(x => x.NodeId, ct);
            var manifests = await db.NodeManifests.AsNoTracking().Where(x => ids.Contains(x.NodeId)).ToDictionaryAsync(x => x.NodeId, ct);
            foreach (var build in page)
            {
                var artifacts = shards[build].ToArray(); var placements = desired[build].ToArray(); var reports = observed[build].ToArray();
                var ready = placements.Select(x => x.NodeId).Distinct().Count(id => others.TryGetValue(id, out var other)
                    && manifests.TryGetValue(id, out var manifest) && other.Routable && policy.Routable(other, true, manifest, now)
                    && EngineCompatibility.Serves(other, artifacts)
                    && FleetTransitions.Ready(policy, [other], [manifest], artifacts, placements, reports, now, window));
                if (ready < replicas) return false;
            }
        }
        return true;
    }
}
