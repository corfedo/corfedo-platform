namespace Corfedo.Data.Entities.Fleet;

/// <summary>Installation policy shared by all Control replicas; startup settings cannot overwrite it.</summary>
public sealed class ServingPolicyState
{
    public int Id { get; set; } = 1;
    public long Revision { get; set; } = 1;
    public int ReplicaCount { get; set; } = 1;
    public int RetentionSeconds { get; set; } = 300;
}
