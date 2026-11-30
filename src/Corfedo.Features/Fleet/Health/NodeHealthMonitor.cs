using Corfedo.Runtime.Execution;
using Corfedo.Work;
using Microsoft.Extensions.Logging;

namespace Corfedo.Features.Fleet.Health;

public sealed record SweepNodeHealth;

/// <summary>
/// Control's node health sweep, every <see cref="Interval"/> across its replicas. Its lease is as short as the interval, so a
/// crashed holder is taken over before the fleet observation records a gap (<see cref="FleetPolicy.ObservationGap"/>), and a failed sweep is
/// retried within seconds.
/// </summary>
public static class NodeHealthMonitor
{
    // Part of the stored recurrence: a change takes a new definition revision. The observation gap is three intervals.
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    // A run every interval leaves a terminal job each time, so ended jobs are kept for a day instead of the host's default.
    public static readonly JobDefinition<SweepNodeHealth> Definition = JobDefinition.Create<SweepNodeHealth>("fleet.node-health", revision: 2,
        policy: new() { Backoff = Backoff.Exponential(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5)), Retention = TimeSpan.FromDays(1) });
}

/// <summary>
/// Records the fleet observation and assesses every node's health and routability, page by page. A node whose assessment fails does not hold
/// back the others; the next sweep assesses it again.
/// </summary>
public sealed class NodeHealthSweep(OperationInvoker destination, ILogger<NodeHealthSweep> logger) : IJobHandler<SweepNodeHealth>
{
    public async ValueTask<JobDisposition> RunAsync(SweepNodeHealth args, JobRun run, CancellationToken cancellationToken)
    {
        var after = "";
        string[] ids;
        do
        {
            ids = await destination.InvokeSystemAsync(new ScanNodeHealth { AfterNodeId = after }, cancellationToken: cancellationToken);
            foreach (var id in ids)
            {
                try { await destination.InvokeSystemAsync(new AssessNodeHealth { NodeId = id }, cancellationToken: cancellationToken); }
                catch (Exception error) when (!cancellationToken.IsCancellationRequested) { logger.EvaluationFailed(error, id); }
                after = id;
            }
        }
        while (ids.Length == ScanNodeHealthHandler.PageSize);
        return JobResult.Completed;
    }
}

internal static partial class NodeHealthSweepLog
{
    [LoggerMessage(Level = LogLevel.Error, Message = "Node health evaluation failed for {NodeId}.")]
    internal static partial void EvaluationFailed(this ILogger logger, Exception error, string nodeId);
}
