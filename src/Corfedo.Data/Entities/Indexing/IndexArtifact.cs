namespace Corfedo.Data.Entities.Indexing;

public enum IndexArtifactKind { Shard = 1, Dependencies = 2, BuildManifest = 4, Credentials = 5 }
public sealed class IndexArtifact
{
    public Guid BuildId { get; set; }
    public IndexArtifactKind Kind { get; set; }
    public int Ordinal { get; set; }
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public int AttemptNumber { get; set; }
    public Guid ArtifactId { get; set; }
    public int? PartitionCount { get; set; }
    public byte[] ContentHash { get; set; } = [];
    public long SizeBytes { get; set; }
    // The memory a search node retains for the loaded artifact, as the indexer declares it: a shard's reader and one-shard
    // superindex segment, and for a build's partition 0 also twice its module share of the tenant's module index; 0 for other kinds.
    public long ResidentBytes { get; set; }
    public int FormatVersion { get; set; }
    public string StorageBackend { get; set; } = "";
    public string StorageKey { get; set; } = "";
}
