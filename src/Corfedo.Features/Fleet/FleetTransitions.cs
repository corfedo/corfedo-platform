using Corfedo.Data.Context;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Features.Fleet.Nodes;
using Microsoft.EntityFrameworkCore;
using Corfedo.Runtime.Changes;
using Corfedo.Data.Entities.System;

namespace Corfedo.Features.Fleet;

internal static class FleetTransitions
{
    public static bool Ready(FleetPolicy policy, EngineNode[] nodes, IEnumerable<NodeManifestState> manifests, IndexArtifact[] artifacts, IEnumerable<DesiredPlacement> desired,
        ObservedPlacement[] observed, DateTimeOffset now, FleetObservationWindow window)
    {
        var shards = artifacts.Where(x => x.Kind == IndexArtifactKind.Shard).ToArray();
        // Readiness is per placement: a fresh watermark for the current incarnation covers each placement assigned at or before
        // its revision, and that placement's observation matches its assignment. Other assignments on the node do not affect it.
        return shards.Length > 0 && nodes.Any(node => policy.Serving(node, now, window)
            && manifests.Any(m => m.NodeId == node.NodeId && m.ReadinessIncarnation == node.Incarnation && m.LastReadinessAt > now - policy.HeartbeatTimeout
            && shards.All(artifact =>
            desired.Any(p => p.NodeId == node.NodeId && p.BuildId == artifact.BuildId && p.Ordinal == artifact.Ordinal && p.Kind == artifact.Kind
                && p.AssignmentRevision <= m.ReadinessRevision
                && observed.Any(o => o.NodeId == node.NodeId && o.BuildId == p.BuildId && o.Ordinal == p.Ordinal && o.Kind == p.Kind
                    && o.NodeIncarnation == node.Incarnation && o.AssignmentRevision == p.AssignmentRevision && o.State == ObservedPlacementState.Ready)))));
    }
    public static async Task<EngineNode[]> LockNodesAsync(CorfedoDbContext db, string[] ids, CancellationToken ct)
    {
        foreach (var id in ids.Order(StringComparer.Ordinal)) await EngineNodes.LockAsync(db, id, ct);
        return await db.EngineNodes.Where(x => ids.Contains(x.NodeId)).OrderBy(x => x.NodeId).ToArrayAsync(ct);
    }
    /// <summary>
    /// Advances the tenant's routing revision and records the change for Gateways. Repository transitions pass the affected repository;
    /// tenant-wide transitions pass null.
    /// </summary>
    public static async Task<long> AdvanceRoutingAsync(CorfedoDbContext db, Guid tenant, long? repository, CancellationToken ct)
    {
        // Atomic increment permits independent repository transitions under shared tenant admission locks.
        var revisions = await db.Database.SqlQuery<long>($"""
            INSERT INTO serving.tenant_routing ("TenantId", "Revision") VALUES ({tenant}, 1)
            ON CONFLICT ("TenantId") DO UPDATE SET "Revision" = serving.tenant_routing."Revision" + 1
            RETURNING "Revision" AS "Value"
            """).ToArrayAsync(ct);
        var revision = revisions.Single();
        ChangeFeed.Repository(db, ChangeKind.Routing, tenant, repository, revision);
        return revision;
    }
}
