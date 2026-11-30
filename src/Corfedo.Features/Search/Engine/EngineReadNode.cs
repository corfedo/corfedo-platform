namespace Corfedo.Features.Search.Engine;

public sealed record EngineReadNode
{
    public required string NodeId { get; init; }
    public required Guid Incarnation { get; init; }
    public required long AuthorityRevision { get; init; }
    public required string Endpoint { get; init; }
    // The node's revocation watermark: the node's certificate must not be issued before it.
    public required DateTimeOffset? RevokedBefore { get; init; }

    // Equal nodes are one process at one address under one revocation watermark. The authority revision orders a node's generations and
    // also advances for placement changes of other repositories, so it does not distinguish replicas.
    public bool Equals(EngineReadNode? other) => other is not null && NodeId == other.NodeId && Incarnation == other.Incarnation
        && Endpoint == other.Endpoint && RevokedBefore == other.RevokedBefore;
    public override int GetHashCode() => HashCode.Combine(NodeId, Incarnation, Endpoint, RevokedBefore);
}
