using Corfedo.Work;

namespace Corfedo.Data.Entities.Indexing;

/// <summary>
/// The Corfedo Work lease source of index builds: an indexer holds a claimed build through Control's engine protocol, as a remote holder whose
/// owner is its incarnation. The epoch is the build's <see cref="IndexBuild.CurrentAttemptNumber"/>, so each claim numbers its attempt and fences
/// writes of earlier ones; the other columns follow the platform's quoted Pascal case names. The partition is the tenant, which binds the expiry
/// handler's scope; there is no partition limit. Expired leases are settled, since an open attempt holds completion capacity. <see cref="Source"/>
/// is the definition the model maps; Control claims with its own lease duration (<see cref="Define"/>), which changes no column.
/// </summary>
public static class BuildLeases
{
    public const string Name = "indexing.build";

    public static readonly LeaseFields Fields = new()
    {
        DueAt = "DueAt", LeaseOwner = "LeaseOwner", LeaseEpoch = nameof(IndexBuild.CurrentAttemptNumber), LeaseExpiresAt = "LeaseExpiresAt",
        Takeovers = "Takeovers", Failures = "Failures", SettledEpoch = "SettledEpoch", LeaseOutstanding = "LeaseOutstanding",
        SettleFailures = "SettleFailures", SettleRetryAt = "SettleRetryAt", CancelRequestedAt = "CancelRequestedAt", ExecutionId = "ExecutionId",
        EndedCompletionId = "EndedCompletionId", EndedDigest = "EndedDigest"
    };

    public static readonly LeaseSource<Guid> Source = Define(TimeSpan.FromSeconds(60));

    public static LeaseSource<Guid> Define(TimeSpan duration) =>
        LeaseSource.Define(Name, StoreLocation.Table("indexing", "builds"), KeyCodec.Guid(nameof(IndexBuild.BuildId)),
            new() { Duration = duration, SettleExpiry = true }, nameof(IndexBuild.TenantId), Fields);
}
