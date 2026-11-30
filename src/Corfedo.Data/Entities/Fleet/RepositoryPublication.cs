namespace Corfedo.Data.Entities.Fleet;

public sealed class RepositoryPublication
{
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public Guid TargetBuildId { get; set; }
    public Guid? ServingBuildId { get; set; }
    // Committer date of the serving build's commit, set with ServingBuildId; the directory orders by it.
    public DateTimeOffset? ServingCommittedAt { get; set; }
    // The absolute retirement promise belongs to this cutover, not to later policy changes or requests.
    public Guid? RetainedBuildId { get; set; }
    public DateTimeOffset? RetainUntil { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public long? PublishedPolicyRevision { get; set; }
    public int? PublishedReplicaCount { get; set; }
    public int? PublishedRetentionSeconds { get; set; }
}
