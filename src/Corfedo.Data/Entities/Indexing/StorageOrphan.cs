namespace Corfedo.Data.Entities.Indexing;

/// <summary>
/// A path under the artifact namespace that belongs to no attempt: an unknown attempt prefix, or a file outside every
/// prefix. It is charged from its first observation and deleted after the orphan grace period.
/// </summary>
public sealed class StorageOrphan
{
    public string Key { get; set; } = "";
    public long Bytes { get; set; }
    public DateTimeOffset FirstObservedAt { get; set; }
    public DateTimeOffset LastObservedAt { get; set; }
}
