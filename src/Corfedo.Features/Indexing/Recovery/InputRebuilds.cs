using Corfedo.Features.Indexing.Rebuilds;
using Corfedo.Runtime.Execution;
using Corfedo.Work;

namespace Corfedo.Features.Indexing.Recovery;

public sealed record ReconcileInputRebuilds;

/// <summary>Control's rebuild reconciler, every <see cref="Interval"/> across its replicas.</summary>
public static class InputRebuilds
{
    public static readonly JobDefinition<ReconcileInputRebuilds> Definition = JobDefinition.Create<ReconcileInputRebuilds>("indexing.input-rebuilds");

    // Part of the stored recurrence: a change takes a new definition revision.
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
}

/// <summary>
/// The rebuild reconciler: scans for repositories whose builds are stale or no longer needed after their inputs changed, then decides each again
/// with its workspace's authority. Requests stop at the first one the admission room defers; the next scan starts its rounds after the
/// workspace of the newest rebuild after input changes.
/// </summary>
public sealed class InputRebuildsExecutor(OperationInvoker destination) : IJobHandler<ReconcileInputRebuilds>
{
    public async ValueTask<JobDisposition> RunAsync(ReconcileInputRebuilds args, JobRun run, CancellationToken cancellationToken)
    {
        foreach (var candidate in await destination.InvokeSystemAsync(new ScanStaleBuilds(), cancellationToken: cancellationToken))
            if (await destination.InvokeSystemAsync(new RequestInputRebuild { Candidate = candidate }, cancellationToken) == InputRebuildOutcome.Deferred) break;
        return JobResult.Completed;
    }
}
