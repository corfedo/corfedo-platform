using Corfedo.Channel.Integrations.Sessions;
using Corfedo.Contracts.Execution;
using Microsoft.Extensions.Logging;

namespace Corfedo.Channel.Integrations.Deliveries.Relay;

/// <summary>
/// A relay's watch of a delivery's run as its requester through the installation: it reads the run from a snapshot into <see cref="Run"/> and
/// continues after the cursor when the watch ends early or fails transiently. A run the requester can no longer read, or an installation that
/// is no longer eligible, ends the watch with <see cref="Unreadable"/> or <see cref="Inactive"/>. Readers lock <see cref="Run"/>; every change
/// calls <c>changed</c>. <see cref="Cursor"/> is the journal sequence read through, starting at the delivery's.
/// </summary>
public sealed class RelayRunWatch(IIntegrationAgentRuns runs, IntegrationActor actor, Guid runId, long cursor, TimeSpan poll, TimeProvider time, ILogger logger,
    Action changed)
{
    private long _cursor = cursor;

    public RelayRun Run { get; } = new();

    public long Cursor => Interlocked.Read(ref _cursor);

    /// <summary>Whether the run can no longer be read; read under the lock of <see cref="Run"/>.</summary>
    public bool Unreadable { get; private set; }

    /// <summary>Whether the installation is no longer eligible; read under the lock of <see cref="Run"/>.</summary>
    public bool Inactive { get; private set; }

    public async Task FollowAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();
        while (true)
        {
            long? after;
            lock (Run) after = Run.Ready ? Run.Cursor : null;
            try
            {
                await foreach (var item in runs.WatchAsync(actor, runId, after, cancellationToken))
                {
                    lock (Run)
                    {
                        Run.Apply(item);
                        Interlocked.Exchange(ref _cursor, Math.Max(_cursor, Run.Cursor));
                    }
                    changed();
                }
                lock (Run) if (Run.Ended) return;
            }
            catch (OperationFailure failure) when (failure.Code is not (FailureCode.Unavailable or FailureCode.DeadlineExceeded or FailureCode.ResourceExhausted))
            {
                logger.LogInformation("Run {RunId} can no longer be read for its delivery ({Code}).", runId, failure.Code);
                lock (Run)
                    if (failure.Code == FailureCode.Unauthenticated) Inactive = true;
                    else Unreadable = true;
                changed();
                return;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogWarning(error, "The watch of run {RunId} failed; it continues after its cursor.", runId);
            }
            await Task.Delay(poll, time, cancellationToken);
        }
    }
}
