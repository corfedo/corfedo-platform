namespace Corfedo.Data.Entities.Indexing;

public enum IndexAttemptState { Running, Accepted, Failed, Expired, Revoked, Completing, Rejected, Reserved }
// Whether the attempt's output prefix may still hold bytes. Reclaiming is irreversible.
public enum AttemptStorageState { Retained, Reclaiming, Reclaimed }
public sealed class IndexBuildAttempt
{
    public Guid BuildId { get; set; }
    public int AttemptNumber { get; set; }
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public string WorkerId { get; set; } = "";
    public Guid WorkerIncarnation { get; set; }
    // The claiming indexer's repository cache; the latest accepted attempt's cache is the repository's preferred cache.
    public Guid? CacheId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    // A committed assignment may have reached the worker even if its reply was lost.
    public DateTimeOffset? AssignedAt { get; set; }
    public IndexAttemptState State { get; set; }
    public string OutputBackend { get; set; } = "";
    public string OutputKeyPrefix { get; set; } = "";
    public decimal ProgressSequence { get; set; }
    public int Phase { get; set; }
    public decimal FilesProcessed { get; set; }
    public decimal BytesProcessed { get; set; }
    public decimal SymbolsExtracted { get; set; }
    public decimal BytesUploaded { get; set; }
    public Guid? CompletionId { get; set; }
    public byte[]? CompletionFingerprint { get; set; }
    public int? FailureKind { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? CompletionReceivedAt { get; set; }
    public int? CompletionOutcomeKind { get; set; }
    public int? CompletionPayloadVersion { get; set; }
    public byte[]? CompletionPayload { get; set; }
    public int ValidationFailureCount { get; set; }
    public string? ValidationLastErrorCode { get; set; }
    public DateTimeOffset? ValidationLastFailedAt { get; set; }
    public DateTimeOffset? ValidationMissingSince { get; set; }
    public byte[]? ValidationMissingArtifactHash { get; set; }
    public int ValidationMissingObservationCount { get; set; }
    public bool CompletionCapacityHeld { get; set; }
    public long MaximumOutputBytes { get; set; }
    public long StorageChargeBytes { get; set; }
    public AttemptStorageState StorageState { get; set; }
}
