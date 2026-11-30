using Corfedo.Runtime.Execution;
using Corfedo.Work;
using Microsoft.Extensions.Logging;

namespace Corfedo.Ai.Execution.Recovery;

public sealed record RecoverAgentDeadlines;

/// <summary>The AI executors' recovery of overdue runs and expired waits, every <see cref="Interval"/> across their replicas.</summary>
public static class AgentRecoverySweep
{
    // Part of the stored recurrence: a change takes a new definition revision.
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    // A run every interval leaves a terminal job each time, so ended jobs are kept for a day instead of the host's default.
    public static readonly JobDefinition<RecoverAgentDeadlines> Definition = JobDefinition.Create<RecoverAgentDeadlines>("ai.deadline-recovery", revision: 2,
        policy: new() { Retention = TimeSpan.FromDays(1) });
}

/// <summary>
/// Ends overdue runs and expired waits, independent of Worker: open runs past their deadline end as deadline-limited, and open waits past their
/// deadline expire. Instances of a lost executor need no recovery: they stay due, and an executor takes them over once their leases expire.
/// </summary>
public sealed class AgentRecoveryExecutor(OperationInvoker invoker, ILogger<AgentRecoveryExecutor> logger) : IJobHandler<RecoverAgentDeadlines>
{
    public async ValueTask<JobDisposition> RunAsync(RecoverAgentDeadlines args, JobRun run, CancellationToken cancellationToken)
    {
        foreach (var candidate in await invoker.InvokeSystemAsync(new ScanAgentRecovery(), cancellationToken: cancellationToken))
            // The scan orders by deadline, so a failing candidate must not hold back the later ones; the next run retries it.
            try
            {
                if (candidate.WaitId is { } wait)
                    await invoker.InvokeSystemAsync(new ExpireAgentWait { TenantId = candidate.TenantId, RunId = candidate.RunId, WaitId = wait }, cancellationToken);
                else await invoker.InvokeSystemAsync(new ExpireAgentRun { TenantId = candidate.TenantId, RunId = candidate.RunId }, cancellationToken);
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested) { logger.CandidateFailed(candidate.RunId, error); }
        return JobResult.Completed;
    }
}

internal static partial class AgentRecoveryLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "AI execution recovery of run {Run} failed; the next recovery retries.")]
    internal static partial void CandidateFailed(this ILogger logger, Guid run, Exception error);
}
