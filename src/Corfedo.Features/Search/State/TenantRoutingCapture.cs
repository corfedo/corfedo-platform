using System.Data;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Features.Fleet;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Engine;
using Corfedo.Features.Search.Reads;

namespace Corfedo.Features.Search.State;

/// <summary>
/// Cold routing capture of a tenant, or of a set of its repositories, in bounded pages under one short coherent database view; no
/// engine or storage calls occur here.
/// </summary>
internal static class TenantRoutingCapture
{
    public static async Task<RoutingView> ReadAsync(ReadContextFactory contexts,
        Guid tenant, long[]? repositories, RoutingStoreOptions options, CancellationToken ct)
    {
        await using var db = contexts.ForTenant(tenant);
        RoutingView snapshot;
        long bytes = 0;
        await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct))
        {
            var routingRevision = await db.TenantRoutingStates.Select(x => (long?)x.Revision).SingleOrDefaultAsync(ct) ?? 0;
            var catalogueRevision = await db.TenantCatalogueStates.Select(x => (long?)x.Revision).SingleOrDefaultAsync(ct) ?? 0;
            var policy = await db.ServingPolicies.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).AsNoTracking().SingleAsync(ct);
            var expected = new TenantRoutingKey { TenantId = tenant, RoutingRevision = routingRevision,
                CatalogueRevision = catalogueRevision, PolicyRevision = policy.Revision };
            var publications = new List<RepositoryPublication>();
            var builds = new List<IndexBuild>();
            var artifacts = new List<IndexArtifact>();
            var placements = new List<RoutingPlacement>();
            var nodeIds = new HashSet<string>(StringComparer.Ordinal);
            long afterRepository = 0;
            while (true)
            {

                var page = await db.RepositoryPublications.AsNoTracking()
                    .Where(x => x.RepositoryId > afterRepository && (repositories == null || repositories.Contains(x.RepositoryId)))
                    .OrderBy(x => x.RepositoryId).Take(64).TagWith("Gateway routing publications").ToArrayAsync(ct);
                Charge(page.Length * 1024L);
                publications.AddRange(page);
                if (page.Length == 0) break;
                var ids = page.SelectMany(x => new[] { x.ServingBuildId, x.RetainedBuildId }).OfType<Guid>().Distinct().ToArray();

                // Capture only accepted identity/provenance fields: indexing configuration and receipt payloads are not routing state.
                var captured = await db.IndexBuilds.AsNoTracking().Where(x => ids.Contains(x.BuildId)).Select(x => new IndexBuild
                { TenantId = x.TenantId, RepositoryId = x.RepositoryId, BuildId = x.BuildId, State = x.State, AcceptedManifestHash = x.AcceptedManifestHash,
                    ArtifactFormat = x.ArtifactFormat, OutputRevision = x.OutputRevision,
                    PinnedCommit = x.PinnedCommit, CommittedAt = x.CommittedAt, RefSelector = x.RefSelector }).ToArrayAsync(ct);
                Charge(captured.Sum(x => (long)x.RefSelector.Length));
                builds.AddRange(captured);
                Guid afterArtifact = Guid.Empty;
                while (true)
                {

                    var members = await db.IndexArtifacts.AsNoTracking().Where(x => ids.Contains(x.BuildId)
                        && (x.Kind == IndexArtifactKind.Shard || x.Kind == IndexArtifactKind.BuildManifest) && x.ArtifactId.CompareTo(afterArtifact) > 0)
                        .OrderBy(x => x.ArtifactId).Take(256).Select(x => new IndexArtifact
                        { TenantId = x.TenantId, RepositoryId = x.RepositoryId, BuildId = x.BuildId, ArtifactId = x.ArtifactId,
                            AttemptNumber = x.AttemptNumber, Kind = x.Kind, Ordinal = x.Ordinal, PartitionCount = x.PartitionCount,
                            ContentHash = x.ContentHash, FormatVersion = x.FormatVersion })
                        .TagWith("Gateway routing artifacts").ToArrayAsync(ct);
                    Charge(members.Length * 512L);
                    artifacts.AddRange(members);
                    if (members.Length < 256) break;
                    afterArtifact = members[^1].ArtifactId;
                }
                string afterNode = "";
                Guid afterBuild = Guid.Empty;
                var afterOrdinal = -1;
                while (true)
                {

                    var desired = db.DesiredPlacements.AsNoTracking().Where(x => ids.Contains(x.BuildId) && x.Kind == IndexArtifactKind.Shard);
                    var assigned = await (from d in desired
                        join o in db.ObservedPlacements.AsNoTracking() on new { d.NodeId, d.BuildId, d.Kind, d.Ordinal }
                            equals new { o.NodeId, o.BuildId, o.Kind, o.Ordinal } into reports
                        from o in reports.DefaultIfEmpty()
                        where d.NodeId.CompareTo(afterNode) > 0
                            || d.NodeId == afterNode && (d.BuildId.CompareTo(afterBuild) > 0 || d.BuildId == afterBuild && d.Ordinal > afterOrdinal)
                        orderby d.NodeId, d.BuildId, d.Ordinal
                        select new RoutingPlacement { NodeId = d.NodeId, BuildId = d.BuildId, Ordinal = d.Ordinal, AssignmentRevision = d.AssignmentRevision,
                            Incarnation = o == null ? null : o.NodeIncarnation, ReportedAssignment = o == null ? null : o.AssignmentRevision,
                            State = o == null ? null : o.State })
                        .Take(256).TagWith("Gateway routing placements").ToArrayAsync(ct);
                    Charge(assigned.Length * 512L);
                    placements.AddRange(assigned);
                    foreach (var row in assigned) nodeIds.Add(row.NodeId);

                    if (assigned.Length < 256) break;
                    var last = assigned[^1];
                    afterNode = last.NodeId;
                    afterBuild = last.BuildId;
                    afterOrdinal = last.Ordinal;
                }
                if (page.Length < 64) break;
                afterRepository = page[^1].RepositoryId;
            }
            var selectedIds = nodeIds.Order(StringComparer.Ordinal).ToArray();
            Charge(selectedIds.Length * 16384L);

            var qualifications = (await NodeAuthorityQuery.Read(db, selectedIds).ToArrayAsync(ct))
                .ToDictionary(x => x.NodeId, StringComparer.Ordinal);
            var nodes = new Dictionary<string, EngineNode>(StringComparer.Ordinal);
            foreach (var page in selectedIds.Chunk(128))
                foreach (var node in await db.EngineNodes.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).AsNoTracking()
                    .Where(x => page.Contains(x.NodeId)).Select(x => new EngineNode { NodeId = x.NodeId, Incarnation = x.Incarnation,
                        AuthorityRevision = x.AuthorityRevision, AdvertisedEndpoint = x.AdvertisedEndpoint, ArtifactFormat = x.ArtifactFormat,
                        ProtocolVersion = x.ProtocolVersion, SupportedProtocolVersions = x.SupportedProtocolVersions,
                        SupportedArtifactFormats = x.SupportedArtifactFormats }).ToArrayAsync(ct)) nodes.Add(node.NodeId, node);
            var byBuild = builds.ToDictionary(x => x.BuildId);
            var artifactsByBuild = artifacts.ToLookup(x => x.BuildId);
            var placementsByBuild = placements.ToLookup(x => x.BuildId);
            var routes = new Dictionary<long, CachedRepositoryRoute>();
            foreach (var publication in publications)
                routes.Add(publication.RepositoryId, new() { RepositoryId = publication.RepositoryId,
                    Serving = Route(publication.ServingBuildId), Retained = Route(publication.RetainedBuildId), RetainUntil = publication.RetainUntil });
            snapshot = new() { Key = expected, RetentionSeconds = policy.RetentionSeconds, CapturedAt = DateTimeOffset.UtcNow, NodeIds = Array.AsReadOnly(selectedIds),
                Nodes = new(qualifications), Repositories = new(routes) };
            await transaction.CommitAsync(ct);

            CachedBuildRoute? Route(Guid? id)
            {
                if (id is null) return null;
                // The publication's foreign keys and the RepeatableRead capture guarantee the build row.
                var unavailable = new CachedBuildRoute { BuildId = id.Value, Commit = byBuild[id.Value].PinnedCommit,
                    CommittedAt = byBuild[id.Value].CommittedAt, Ref = byBuild[id.Value].RefSelector, Replicas = [] };
                var accepted = artifactsByBuild[id.Value].ToArray();
                if (!byBuild.TryGetValue(id.Value, out var build) || !AcceptedArtifacts.Complete(build, accepted)) return unavailable;
                var shards = accepted.Where(x => x.Kind == IndexArtifactKind.Shard).OrderBy(x => x.Ordinal).ToArray();
                var replicas = new List<CachedBuildReplica>();
                foreach (var assigned in placementsByBuild[id.Value].GroupBy(x => x.NodeId))
                {
                    if (!nodes.TryGetValue(assigned.Key, out var node) || !qualifications.TryGetValue(assigned.Key, out var qualification)
                        || !EngineCompatibility.Serves(node, accepted) || qualification.ReadinessIncarnation != node.Incarnation
                        || qualification.LastReadinessAt is null) continue;
                    var parts = assigned.ToDictionary(x => x.Ordinal);
                    // Keep exact READY shape even if time has expired. A heartbeat renewing the watermark refreshes its time without
                    // reloading artifacts.
                    if (shards.Any(shard => !parts.TryGetValue(shard.Ordinal, out var part) || part.Incarnation != node.Incarnation
                        || part.ReportedAssignment != part.AssignmentRevision || part.State != ObservedPlacementState.Ready)) continue;
                    replicas.Add(new() { Qualification = qualification, Node = new() { NodeId = node.NodeId, Incarnation = node.Incarnation, Endpoint = node.AdvertisedEndpoint,
                        AuthorityRevision = node.AuthorityRevision, RevokedBefore = qualification.RevokedBefore,
                        ServesRankingRounds = EngineCompatibility.ServesRankingRounds(node.SupportedProtocolVersions) },
                        Shards = Array.AsReadOnly(shards.Select(a => new ShardReadPin { ArtifactId = a.ArtifactId, Attempt = a.AttemptNumber,
                            Commit = build.PinnedCommit, Ordinal = a.Ordinal, PartitionCount = a.PartitionCount!.Value,
                            AssignmentRevision = parts[a.Ordinal].AssignmentRevision }).ToArray()) });
                }
                return unavailable with { Replicas = Array.AsReadOnly(replicas.OrderBy(x => x.Node.NodeId, StringComparer.Ordinal).ToArray()) };
            }
        }
        return snapshot;

        void Charge(long additional)
        {
            bytes += additional;
            if (bytes > options.MaximumBytes) throw new OperationFailure(FailureCode.ResourceExhausted, "Routing capture exceeds the configured capacity.");
        }
    }
    private sealed record RoutingPlacement
    {
        public required string NodeId { get; init; }
        public Guid BuildId { get; init; }
        public int Ordinal { get; init; }
        public long AssignmentRevision { get; init; }
        public Guid? Incarnation { get; init; }
        public long? ReportedAssignment { get; init; }
        public ObservedPlacementState? State { get; init; }
    }
}
