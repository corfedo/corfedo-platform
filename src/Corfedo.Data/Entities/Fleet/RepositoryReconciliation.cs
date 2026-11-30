namespace Corfedo.Data.Entities.Fleet;

public enum ReconciliationOutcome
{
    Pending, WaitingForCapacity, Loading, ArtifactLoadFailed, Unavailable, Converged, Deleted, Failed
}

public enum PlacementWaitingReason { None, Nodes, Bytes, Shards, Retention, RefreshRequiresTwoProcesses, InsufficientServingReplicas }

/// <summary>
/// The outcome of the latest placement reconciliation of one repository, with the policy revision it evaluated. Its runs are the
/// Corfedo Work reconcile source <see cref="FleetReconcileSources.Repositories"/>, whose columns are mapped as shadow properties.
/// </summary>
public sealed class RepositoryReconciliation
{
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public long EvaluatedPolicyRevision { get; set; }
    public DateTimeOffset? LastEvaluatedAt { get; set; }
    public ReconciliationOutcome Outcome { get; set; }
    public int DesiredReplicaCount { get; set; } = 1;
    public int ServingReadyReplicaCount { get; set; }
    public int TargetReadyReplicaCount { get; set; }
    public int EligibleNodeCount { get; set; }
    public PlacementWaitingReason WaitingReason { get; set; }
    public DateTimeOffset? RetryAt { get; set; }
    public string? LastError { get; set; }
}
