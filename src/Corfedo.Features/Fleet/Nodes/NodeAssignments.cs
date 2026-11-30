using Corfedo.Data.Context;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Engine.Protocol.V1;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Engine;

namespace Corfedo.Features.Fleet.Nodes;

internal static class NodeAssignments
{
    /// <summary>The bytes an entry adds to its message: field tag, length and body.</summary>
    public static int FramedSize(IMessage entry)
    {
        var size = entry.CalculateSize();
        return 1 + CodedOutputStream.ComputeLengthSize(size) + size;
    }

    /// <summary>
    /// Cuts a set into parts of at most <see cref="EngineLimits.PartBytes"/>, entries in order. A part closes only when the next entry
    /// does not fit, so a set within the node's assignment count needs at most <see cref="EngineLimits.MaxParts"/>. An empty set is one empty part.
    /// </summary>
    public static List<AssignmentPart> Parts(AssignmentSnapshot snapshot)
    {
        var parts = new List<AssignmentPart>();
        AssignmentPart part = null!; var size = 0;
        void Next()
        {
            // The widest part count is reserved until the count is known.
            part = new AssignmentPart { Node = snapshot.Node, SnapshotRevision = snapshot.SnapshotRevision, Part = (uint)parts.Count, PartCount = uint.MaxValue };
            parts.Add(part); size = part.CalculateSize();
        }
        void Reserve(IMessage entry)
        {
            var bytes = FramedSize(entry);
            if (size + bytes > EngineLimits.PartBytes) Next();
            size += bytes;
        }
        Next();
        foreach (var entry in snapshot.Search) { Reserve(entry); part.Search.Add(entry); }
        foreach (var p in parts) p.PartCount = (uint)parts.Count;
        return parts;
    }

    public static async Task<AssignmentSnapshot> ReadAsync(CorfedoDbContext db, EngineNode node, CancellationToken cancellationToken)
    {
        var manifest = await db.NodeManifests.AsNoTracking().SingleAsync(x => x.NodeId == node.NodeId, cancellationToken);
        var snapshot = new AssignmentSnapshot { Node = new NodeIdentity { NodeId = node.NodeId, Incarnation = EngineGuid.ToBytes(node.Incarnation) }, SnapshotRevision = (ulong)manifest.Revision };
        // Node-constrained canonical input is shared by authenticated transport and capacity admission.
        var rows = await ShardsAsync(db, node.NodeId, cancellationToken);
        snapshot.Search.Add(rows.Select(x => new SearchPlacement { Artifact = AcceptedArtifacts.Reference(x.Artifact, x.SourceRevision), AssignmentRevision = (ulong)x.Placement.AssignmentRevision }));
        return snapshot;
    }

    /// <summary>A node's shard placements with their artifacts and source revisions, ordered by artifact.</summary>
    public static async Task<ShardPlacement[]> ShardsAsync(CorfedoDbContext db, string nodeId, CancellationToken ct)
    {
        // Placements and artifacts are read separately and matched here. A single join on the artifact key can be planned as
        // a (BuildId, Kind) probe with Ordinal as a join filter, which is quadratic in a build's shards under stale statistics.
        var placements = await db.AcrossTenants(db.DesiredPlacements).AsNoTracking()
            .Where(x => x.NodeId == nodeId && x.Kind == IndexArtifactKind.Shard).ToArrayAsync(ct);
        var builds = placements.Select(x => x.BuildId).Distinct().ToArray();
        var artifacts = await (from artifact in db.AcrossTenants(db.IndexArtifacts).AsNoTracking()
                               join build in db.AcrossTenants(db.IndexBuilds) on artifact.BuildId equals build.BuildId
                               where builds.Contains(artifact.BuildId) && artifact.Kind == IndexArtifactKind.Shard
                               select new { Artifact = artifact, build.PinnedCommit }).ToDictionaryAsync(x => (x.Artifact.BuildId, x.Artifact.Ordinal), ct);
        return placements.Select(p => { var a = artifacts[(p.BuildId, p.Ordinal)]; return new ShardPlacement { Placement = p, Artifact = a.Artifact, SourceRevision = a.PinnedCommit }; })
            .OrderBy(x => x.Artifact.ArtifactId).ToArray();
    }

    /// <summary>
    /// Whether the node's entries stay within its assignment count when its shard entries of the repository are replaced
    /// by <paramref name="assignments"/>, which carry the widest assignment revision. An entry over <see cref="EngineLimits.MaxEntryBytes"/> can
    /// never be assigned, so it fails the placement instead of waiting for capacity.
    /// </summary>
    public static async Task<bool> FitsRepositoryAsync(CorfedoDbContext db, EngineNode node, long repository,
        IReadOnlyCollection<SearchPlacement> assignments, CancellationToken ct)
    {
        foreach (var entry in assignments)
            if (FramedSize(entry) is var size && size > EngineLimits.MaxEntryBytes)
                throw new InvalidOperationException($"Shard artifact {EngineGuid.FromBytes(entry.Artifact.ArtifactId)} of repository {repository} "
                    + $"encodes to {size} bytes as an assignment entry; the engine accepts at most {EngineLimits.MaxEntryBytes}.");
        return await CountAsync(db, node.NodeId, repository, ct) + assignments.Count <= node.MaximumAssignments;
    }

    // The node's shard entries without the repository's, which are replaced. Reviewed cross-tenant count, constrained to the node.
    private static Task<int> CountAsync(CorfedoDbContext db, string nodeId, long repository, CancellationToken ct) =>
        db.AcrossTenants(db.DesiredPlacements).CountAsync(p => p.NodeId == nodeId && p.Kind == IndexArtifactKind.Shard && p.RepositoryId != repository, ct);
}

internal sealed record ShardPlacement
{
    public required DesiredPlacement Placement { get; init; }
    public required IndexArtifact Artifact { get; init; }
    public required string SourceRevision { get; init; }
}
