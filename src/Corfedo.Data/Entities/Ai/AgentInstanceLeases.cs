using Corfedo.Work;

namespace Corfedo.Data.Entities.Ai;

/// <summary>
/// The Corfedo Work lease source of agent instances: a due instance is claimed by an AI executor, which holds it while its attempt runs.
/// The columns follow the platform's quoted Pascal case names; the partition is the tenant. <see cref="Source"/> is the definition the model
/// maps and that schedules and cancellation requests use; an executor claims with its own policy (<see cref="Define"/>), which changes no column.
/// </summary>
public static class AgentInstanceLeases
{
    public const string Name = "ai.agent-instance";

    public static readonly LeaseFields Fields = new()
    {
        DueAt = "DueAt", LeaseOwner = "LeaseOwner", LeaseEpoch = "LeaseEpoch", LeaseExpiresAt = "LeaseExpiresAt", Takeovers = "Takeovers",
        Failures = "Failures", SettledEpoch = "SettledEpoch", LeaseOutstanding = "LeaseOutstanding", SettleFailures = "SettleFailures",
        SettleRetryAt = "SettleRetryAt", CancelRequestedAt = "CancelRequestedAt", ExecutionId = "ExecutionId", EndedCompletionId = "EndedCompletionId",
        EndedDigest = "EndedDigest"
    };

    public static readonly LeaseSource<Guid> Source = Define(new() { Duration = TimeSpan.FromMinutes(1) });

    public static LeaseSource<Guid> Define(LeasePolicy policy) =>
        LeaseSource.Define(Name, StoreLocation.Table("ai", "agent_instances"), KeyCodec.Guid(nameof(AgentInstance.AgentInstanceId)), policy,
            nameof(AgentInstance.TenantId), Fields);
}
