using System.Collections.ObjectModel;
using Corfedo.Features.Search.Engine;
using Corfedo.Features.Search.Reads;

namespace Corfedo.Features.Search.State;

public sealed record TenantRoutingKey
{
    public Guid TenantId { get; init; }
    public long CatalogueRevision { get; init; }
    public long RoutingRevision { get; init; }
    public long PolicyRevision { get; init; }
    public static TenantRoutingKey From(ReadAuthorityView authority) => new() { TenantId = authority.Caller.TenantId,
        CatalogueRevision = authority.CatalogueRevision, RoutingRevision = authority.RoutingRevision, PolicyRevision = authority.PolicyRevision };
}

internal sealed record CachedBuildReplica
{
    public required NodeAuthority Qualification { get; init; }
    public required EngineReadNode Node { get; init; }
    public required IReadOnlyList<ShardReadPin> Shards { get; init; }
}
internal sealed record CachedBuildRoute
{
    public required Guid BuildId { get; init; }
    // The build's full commit SHA.
    public required string Commit { get; init; }
    // The commit's committer date.
    public DateTimeOffset? CommittedAt { get; init; }
    // The ref the build indexed: HEAD, a refs/heads/ or refs/tags/ name, or a commit SHA.
    public required string Ref { get; init; }
    public required IReadOnlyList<CachedBuildReplica> Replicas { get; init; }
}
internal sealed record CachedRepositoryRoute
{
    public required long RepositoryId { get; init; }
    public CachedBuildRoute? Serving { get; init; }
    public CachedBuildRoute? Retained { get; init; }
    public DateTimeOffset? RetainUntil { get; init; }
}

/// <summary>Internal tenant-wide metadata; callers project only their authorized IDs before exposing any membership.</summary>
internal sealed record RoutingView
{
    public required TenantRoutingKey Key { get; init; }
    public int RetentionSeconds { get; init; }
    public required DateTimeOffset CapturedAt { get; init; }
    public required IReadOnlyList<string> NodeIds { get; init; }
    public required ReadOnlyDictionary<string, NodeAuthority> Nodes { get; init; }
    public required ReadOnlyDictionary<long, CachedRepositoryRoute> Repositories { get; init; }

    public Guid? ServingBuild(long repositoryId) => Repositories.GetValueOrDefault(repositoryId)?.Serving?.BuildId;

    // Stable node identity, routability and revocation watermark. The operator's state is not compared: a node that starts draining keeps
    // serving the reads that captured it. Authority and manifest revisions are not compared: they also advance for placement changes of
    // other repositories, so a captured replica stays eligible while its own placements are unchanged, and placement changes reach the
    // route through recapture.
    public static bool SameQualification(NodeAuthority captured, NodeAuthority current) =>
        captured.NodeId == current.NodeId && captured.Incarnation == current.Incarnation
        && captured.Endpoint == current.Endpoint && captured.Role == current.Role && captured.Routable == current.Routable
        && captured.RevokedBefore == current.RevokedBefore;

}
