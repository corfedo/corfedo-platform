namespace Corfedo.Features.Search.Engine;

public sealed record EngineReadNode
{
    public required string NodeId { get; init; }
    public required Guid Incarnation { get; init; }
    public required long AuthorityRevision { get; init; }
    public required string Endpoint { get; init; }
    // The node's revocation watermark: the node's certificate must not be issued before it.
    public required DateTimeOffset? RevokedBefore { get; init; }
    // The node serves the module ranking rounds (EngineCompatibility.ServesRankingRounds). False for a node whose supported protocol
    // versions were not read, so such a node never takes part in the rounds.
    public bool ServesRankingRounds { get; init; }

    // Equal nodes are one process at one address under one revocation watermark. The authority revision orders a node's generations and
    // also advances for placement changes of other repositories, so it does not distinguish replicas. The ranking rounds capability is
    // fixed for an incarnation: Control fences a registration that repeats an incarnation with another request, so a node changes its
    // supported versions only as a new incarnation, and the incarnation already distinguishes it.
    public bool Equals(EngineReadNode? other) => other is not null && NodeId == other.NodeId && Incarnation == other.Incarnation
        && Endpoint == other.Endpoint && RevokedBefore == other.RevokedBefore;
    public override int GetHashCode() => HashCode.Combine(NodeId, Incarnation, Endpoint, RevokedBefore);
}
