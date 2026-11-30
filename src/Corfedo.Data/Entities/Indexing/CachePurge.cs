namespace Corfedo.Data.Entities.Indexing;

/// <summary>
/// An entry of the purge feed that indexers apply to their repository caches: the repository's entry, or every entry of the
/// tenant when <see cref="RepositoryId"/> is null. Sequences increase in commit order; rows are deleted after the retention period.
/// </summary>
public sealed class CachePurge
{
    public long Sequence { get; set; }
    public Guid TenantId { get; set; }
    public long? RepositoryId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
