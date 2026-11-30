namespace Corfedo.Data.Entities.Catalog;

/// <summary>Worker-owned physical cleanup intent behind the canonical repository deletion fence.</summary>
public sealed class RepositoryCleanupIntent
{
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public long FenceRevision { get; set; }
    public DateTimeOffset RequestedAt { get; set; }
    public bool ArtifactCleanupPending { get; set; } = true;
    public bool ProjectionCleanupPending { get; set; } = true;
}
