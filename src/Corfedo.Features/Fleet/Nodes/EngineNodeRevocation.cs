using System.Data;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Fleet.NodeChanges;
using Corfedo.Work;

namespace Corfedo.Features.Fleet.Nodes;

/// <summary>
/// Revokes an engine node (<c>engine-node revoke</c>): sets <see cref="EngineNode.RevokedBefore"/> to the database time, so certificates
/// issued before it and the node's current registration are refused, and makes the node unroutable. The node returns by registering with a
/// certificate issued afterwards. A node that never registered has no row and cannot be revoked.
/// </summary>
[Operation("fleet.engine_node.revoke", PlatformRole.Operator)]
public sealed record RevokeEngineNode : IInstallationOperation<EngineNodeStatus>
{
    public required string NodeId { get; init; }
}

/// <summary>An engine node's admission state, its operator state and whether it is safe to remove (<c>engine-node status</c>).</summary>
[Operation("fleet.engine_node.status", PlatformRole.Operator)]
public sealed record ReadEngineNodeStatus : IInstallationOperation<EngineNodeStatus>
{
    public required string NodeId { get; init; }
}

public sealed record EngineNodeStatus
{
    public required string NodeId { get; init; }
    public required EngineNodeRole Role { get; init; }
    public required Guid Incarnation { get; init; }
    public required EngineNodeState State { get; init; }
    /// <summary>Database time of the current registration.</summary>
    public required DateTimeOffset RegisteredAt { get; init; }
    public DateTimeOffset? RevokedBefore { get; init; }
    /// <summary>Whether the current registration is at or after <see cref="RevokedBefore"/>.</summary>
    public required bool Admitted { get; init; }

    /// <summary>
    /// For a search node, whether removing it takes no copy a repository needs: every build with a copy on the node has the serving
    /// policy's replica count of ready copies on other admitted, routable nodes that are not draining. True for a node without copies;
    /// null for an indexer.
    /// </summary>
    public bool? SafeToRemove { get; init; }

    /// <summary>The status of <paramref name="nodeId"/> from one snapshot of the database, outside any open transaction.</summary>
    internal static async Task<EngineNodeStatus> ReadAsync(CorfedoDbContext db, FleetPolicy policy, string nodeId, CancellationToken ct)
    {
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var node = await db.EngineNodes.AsNoTracking().SingleOrDefaultAsync(x => x.NodeId == nodeId, ct) ?? throw NeverRegistered();
        var safe = node.Role == EngineNodeRole.Search ? await EngineNodeRemoval.SafeAsync(db, policy, node, ct) : (bool?)null;
        await snapshot.CommitAsync(ct);
        return new()
        {
            NodeId = node.NodeId, Role = node.Role, Incarnation = node.Incarnation, State = node.State, RegisteredAt = node.RegisteredAt,
            RevokedBefore = node.RevokedBefore, Admitted = node.RevokedBefore is not { } revoked || node.RegisteredAt >= revoked,
            SafeToRemove = safe
        };
    }

    internal static OperationFailure NeverRegistered() => new(FailureCode.NotFound, "The engine node has never registered.");
}

public sealed class RevokeEngineNodeHandler(CorfedoDbContext db, FleetPolicy policy, JobOperations jobs, AuditLog audit) : IOperationHandler<RevokeEngineNode, EngineNodeStatus>
{
    public async ValueTask<EngineNodeStatus> Handle(RevokeEngineNode request, CancellationToken ct)
    {
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '2s'", ct);
            await EngineNodes.LockAsync(db, request.NodeId, ct);
            var node = await db.EngineNodes.SingleOrDefaultAsync(x => x.NodeId == request.NodeId, ct) ?? throw EngineNodeStatus.NeverRegistered();
            var now = await FleetDatabaseClock.ReadAsync(db, ct);
            node.RevokedBefore = now;
            node.Routable = false;
            await NodeChangeWork.RecordAsync(db, jobs, node, ct);
            audit.Append(db, AuditSource.Operator(await audit.SystemActorAsync(db, ct), "engine-node revoke"),
                AuditActions.EngineNodeRevoked.For(AuditRef.Node(node.NodeId), new() { RevokedBefore = now }).WithTime(now));
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        return await EngineNodeStatus.ReadAsync(db, policy, request.NodeId, ct);
    }
}

public sealed class ReadEngineNodeStatusHandler(CorfedoDbContext db, FleetPolicy policy) : IOperationHandler<ReadEngineNodeStatus, EngineNodeStatus>
{
    public async ValueTask<EngineNodeStatus> Handle(ReadEngineNodeStatus request, CancellationToken ct) =>
        await EngineNodeStatus.ReadAsync(db, policy, request.NodeId, ct);
}
