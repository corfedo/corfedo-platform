using Corfedo.Data.Entities.Ai;
using Corfedo.Work;

namespace Corfedo.Ai.Execution.Leases;

/// <summary>
/// The executor's registration of the agent instance lease source (<see cref="AgentInstanceLeases"/>) with its policy: the executor's lease
/// duration, and takeovers and failed attempts backing off as counted recoveries do, from the recovery backoff doubling per consecutive one.
/// </summary>
public sealed class AgentInstanceSource(AgentExecutionOptions options)
{
    public LeaseSource<Guid> Source { get; } = AgentInstanceLeases.Define(new()
    {
        Duration = options.Lease, TakeoverBackoff = Backoff(options), FailureBackoff = Backoff(options)
    });

    /// <summary>The delay before an instance with this many consecutive recoveries runs again.</summary>
    public static TimeSpan RecoveryDelay(AgentExecutionOptions options, int recoveries) => options.RecoveryBackoff * (1 << Math.Max(recoveries - 1, 0));

    private static Backoff Backoff(AgentExecutionOptions options) =>
        Work.Backoff.Exponential(options.RecoveryBackoff, RecoveryDelay(options, options.MaximumConsecutiveRecoveries));
}
