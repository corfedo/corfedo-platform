using Corfedo.Work;

namespace Corfedo.Data.Entities.Integrations;

/// <summary>
/// The Corfedo Work lease source of recorded inbound requests: a due request is claimed by an integrations process, which holds it while it
/// processes the request. The columns follow the platform's quoted Pascal case names. The source has no partition: a request of an unknown
/// installation has no tenant, and processing binds no tenant to the lease. <see cref="Source"/> is the definition the model maps and that the
/// record's due signal names; the integrations role claims with its own policy (<see cref="Define"/>), which changes no column.
/// </summary>
public static class IntegrationInboundLeases
{
    public const string Name = "integrations.inbound";

    public static readonly LeaseFields Fields = new()
    {
        DueAt = "DueAt", LeaseOwner = "LeaseOwner", LeaseEpoch = "LeaseEpoch", LeaseExpiresAt = "LeaseExpiresAt", Takeovers = "Takeovers",
        Failures = "Failures", SettledEpoch = "SettledEpoch", LeaseOutstanding = "LeaseOutstanding", SettleFailures = "SettleFailures",
        SettleRetryAt = "SettleRetryAt", CancelRequestedAt = "CancelRequestedAt", ExecutionId = "ExecutionId", EndedCompletionId = "EndedCompletionId",
        EndedDigest = "EndedDigest"
    };

    public static readonly LeaseSource<Guid> Source = Define(new() { Duration = TimeSpan.FromSeconds(30) });

    public static LeaseSource<Guid> Define(LeasePolicy policy) =>
        LeaseSource.Define(Name, StoreLocation.Table("channels", "integration_inbound_records"), KeyCodec.Guid(nameof(IntegrationInboundRecord.InboundId)),
            policy, partition: null, Fields);
}
