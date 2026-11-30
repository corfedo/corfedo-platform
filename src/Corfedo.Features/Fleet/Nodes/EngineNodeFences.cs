using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Fleet;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Fleet.Nodes;

/// <summary>
/// Admission of engine nodes in product state. A node's certificate authenticates it at the engine listener; revocation
/// (<see cref="EngineNode.RevokedBefore"/>) refuses certificates issued before it and the incarnation registered before it.
/// </summary>
internal static class EngineNodeFences
{
    // Reviewed installation metadata only. Callers restrict nodes to their placement candidates or authorized canonical artifacts.
    public static IQueryable<AdmittedEngineNode> AdmittedNodes(CorfedoDbContext db) =>
        from node in db.EngineNodes.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess])
        where node.RevokedBefore == null || node.RegisteredAt >= node.RevokedBefore
        select new AdmittedEngineNode { Node = node };

    /// <summary>
    /// The caller is node <paramref name="nodeId"/> with <paramref name="role"/>, its certificate is valid at <paramref name="now"/>, and the
    /// node row, when there is one, has not revoked it. Runs after the node lock.
    /// </summary>
    public static void RequireCertificate(EngineCaller caller, string nodeId, EngineNodeRole role, EngineNode? node, DateTimeOffset now)
    {
        if (caller.NodeId != nodeId || caller.Role != role || caller.NotAfter <= now
            || node is { RevokedBefore: { } revoked } && caller.NotBefore < revoked) throw Denied();
    }

    /// <summary><see cref="RequireCertificate"/> for the node's current incarnation, which must have registered after any revocation.</summary>
    public static void RequireBound(EngineCaller caller, EngineNode node, DateTimeOffset now)
    {
        RequireCertificate(caller, node.NodeId, node.Role, node, now);
        if (node.RevokedBefore is { } revoked && node.RegisteredAt < revoked) throw Denied();
    }

    /// <summary><see cref="RequireCertificate"/> for a node read under the node lock.</summary>
    public static async Task RequireLiveAsync(CorfedoDbContext db, EngineCaller caller, string nodeId, EngineNodeRole role,
        DateTimeOffset now, CancellationToken ct) =>
        RequireCertificate(caller, nodeId, role, await db.EngineNodes.AsNoTracking().SingleOrDefaultAsync(x => x.NodeId == nodeId, ct), now);

    private static OperationFailure Denied() => new(FailureCode.Unauthenticated, "The engine certificate is expired, revoked or not this node's.");
}

internal sealed record AdmittedEngineNode
{
    public required EngineNode Node { get; init; }
}
