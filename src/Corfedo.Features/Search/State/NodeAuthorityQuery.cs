using Corfedo.Data.Context;
using Corfedo.Data.Entities.Fleet;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Search.State;

internal static class NodeAuthorityQuery
{
    /// <summary>The qualification of the given nodes, or of every search node when <paramref name="ids"/> is null.</summary>
    internal static IQueryable<NodeAuthority> Read(CorfedoDbContext db, string[]? ids)
    {
        var nodes = from node in db.EngineNodes.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).AsNoTracking()
            join incarnation in db.EngineIncarnations.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess])
                on new { node.NodeId, node.Incarnation } equals new { incarnation.NodeId, incarnation.Incarnation }
            join manifest in db.NodeManifests.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]) on node.NodeId equals manifest.NodeId
            // A registration from before the node's revocation is not admitted.
            where node.RevokedBefore == null || node.RegisteredAt >= node.RevokedBefore
            select new NodeAuthority
            {
                NodeId = node.NodeId, Incarnation = node.Incarnation, AuthorityRevision = node.AuthorityRevision,
                Endpoint = node.AdvertisedEndpoint, Role = node.Role, State = node.State, Routable = node.Routable,
                RevokedBefore = node.RevokedBefore,
                SnapshotRevision = manifest.Revision, ReadinessIncarnation = manifest.ReadinessIncarnation,
                ReadinessRevision = manifest.ReadinessRevision, LastReadinessAt = manifest.LastReadinessAt
            };
        return ids is null ? nodes.Where(x => x.Role == EngineNodeRole.Search) : nodes.Where(x => ids.Contains(x.NodeId));
    }
}
