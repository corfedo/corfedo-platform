using Corfedo.Data.Entities.Fleet;
using Corfedo.Runtime.Authorization;

namespace Corfedo.Features.Search.State;

public sealed record ReadAuthorityView
{
    public required ProductAccess Caller { get; init; }
    public DateTimeOffset Now { get; init; }
    public long CatalogueRevision { get; init; }
    public long RoutingRevision { get; init; }
    public long PolicyRevision { get; init; }
    public int RetentionSeconds { get; init; }
    public required IReadOnlyList<NodeAuthority> Nodes { get; init; }
}

public sealed record NodeAuthority
{
    public required string NodeId { get; init; }
    public Guid Incarnation { get; init; }
    public long AuthorityRevision { get; init; }
    public required string Endpoint { get; init; }
    public EngineNodeRole Role { get; init; }
    public EngineNodeState State { get; init; }
    public DateTimeOffset? RevokedBefore { get; init; }
    // Control's routability verdict; trusted only while Control's observation is current (NodeStore.Current).
    public bool Routable { get; init; }
    public long SnapshotRevision { get; init; }
    public Guid? ReadinessIncarnation { get; init; }
    public long? ReadinessRevision { get; init; }
    public DateTimeOffset? LastReadinessAt { get; init; }
}
