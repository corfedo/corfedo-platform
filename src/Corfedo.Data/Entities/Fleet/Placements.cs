using Corfedo.Data.Entities.Indexing;

namespace Corfedo.Data.Entities.Fleet;

public sealed class NodeManifestState
{
    public string NodeId { get; set; } = "";
    public long Revision { get; set; } = 1;
    // Only a complete exact report sets this incarnation/snapshot qualification; heartbeats carrying the current generation renew it.
    public Guid? ReadinessIncarnation { get; set; }
    public long? ReadinessRevision { get; set; }
    public DateTimeOffset? LastReadinessAt { get; set; }
    // Identifies the last full readiness report accepted for the node's incarnation and snapshot revision; never reused.
    public long ReadinessGeneration { get; set; }
    // The newest assignment snapshot the node refused, with the diagnostic it reported and when Control first saw that refusal. Set from
    // the node's readiness reports while they carry the refusal; a report without one clears it.
    public long? RefusedRevision { get; set; }
    public string? RefusalCode { get; set; }
    public string? RefusalMessage { get; set; }
    public DateTimeOffset? RefusedAt { get; set; }
}

public sealed class TenantRoutingState
{
    public Guid TenantId { get; set; }
    public long Revision { get; set; } = 1;
}

public sealed class DesiredPlacement
{
    public string NodeId { get; set; } = "";
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public Guid BuildId { get; set; }
    public IndexArtifactKind Kind { get; set; }
    public int Ordinal { get; set; }
    public long AssignmentRevision { get; set; }
}

public enum ObservedPlacementState { Loading = 1, Ready = 2, Failed = 3 }

public sealed class ObservedPlacement : IObservedDiagnostic
{
    public string NodeId { get; set; } = "";
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public Guid BuildId { get; set; }
    public IndexArtifactKind Kind { get; set; }
    public int Ordinal { get; set; }
    public Guid NodeIncarnation { get; set; }
    public long AssignmentRevision { get; set; }
    public ObservedPlacementState State { get; set; }
    // When state, assignment revision or incarnation last changed. Freshness is the node's readiness watermark.
    public DateTimeOffset StateChangedAt { get; set; }
    public string? DiagnosticCode { get; set; }
    public string? DiagnosticMessage { get; set; }
    public DateTimeOffset? FailureObservedAt { get; set; }
}
