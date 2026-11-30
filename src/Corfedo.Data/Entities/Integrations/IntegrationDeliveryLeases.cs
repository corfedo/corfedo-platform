using Corfedo.Work;

namespace Corfedo.Data.Entities.Integrations;

/// <summary>
/// The Corfedo Work lease source of open deliveries: a due delivery is claimed by a relay process, which holds it while it carries the run's
/// answer. The columns follow the platform's quoted Pascal case names; the partition is the tenant. <see cref="Source"/> is the definition the
/// model maps and that schedules and cancellation requests use; a relay claims with its own policy (<see cref="Define"/>), which changes no column.
/// </summary>
public static class IntegrationDeliveryLeases
{
    public const string Name = "integrations.delivery";

    public static readonly LeaseFields Fields = new()
    {
        DueAt = "DueAt", LeaseOwner = "LeaseOwner", LeaseEpoch = "LeaseEpoch", LeaseExpiresAt = "LeaseExpiresAt", Takeovers = "Takeovers",
        Failures = "Failures", SettledEpoch = "SettledEpoch", LeaseOutstanding = "LeaseOutstanding", SettleFailures = "SettleFailures",
        SettleRetryAt = "SettleRetryAt", CancelRequestedAt = "CancelRequestedAt", ExecutionId = "ExecutionId", EndedCompletionId = "EndedCompletionId",
        EndedDigest = "EndedDigest"
    };

    public static readonly LeaseSource<Guid> Source = Define(new() { Duration = TimeSpan.FromSeconds(30) });

    public static LeaseSource<Guid> Define(LeasePolicy policy) =>
        LeaseSource.Define(Name, StoreLocation.Table("channels", "integration_deliveries"), KeyCodec.Guid(nameof(IntegrationDelivery.RunId)), policy,
            nameof(IntegrationDelivery.TenantId), Fields);
}
