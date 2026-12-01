using Corfedo.Channel.Integrations.Runs;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Inbox;
using Corfedo.Runtime.Execution;
using Corfedo.Work;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Channel.Integrations.Inbound.Processing;

/// <summary>
/// The registration of the inbound lease source (<see cref="IntegrationInboundLeases"/>) with the integrations role's policy: its lease duration,
/// renewed while a request is processed, the requests one process holds at once, and the backoff of a handler that fails without ending or
/// releasing its request, as when the request cannot be read or its end not committed.
/// </summary>
public static class InboundRequestSource
{
    public const int Capacity = 4;

    public static LeaseSource<Guid> Source { get; } = IntegrationInboundLeases.Define(new()
    {
        Duration = TimeSpan.FromSeconds(30), FailureBackoff = Backoff.Exponential(TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(2))
    });
}

/// <summary>
/// Processes a claimed request (<see cref="IntegrationRuns.ProcessAsync"/>) on <see cref="InboundProcessingSchedule"/> while this process holds its
/// lease; Corfedo Work claims due requests, renews the leases and takes over those whose holder was lost. An attempt stopped by its execution
/// timeout counts as a transient failure. A transient failure gives the request back as failed, due after the schedule's next delay; a process
/// that stops gives it back at once, and Corfedo Work then counts its attempts from the first again. Processing that gives up tells the
/// requester and records the failure with its code. A request claimed once its processing counts as abandoned
/// (<see cref="IntegrationInboundSchedule.Abandoned"/> after it was received, or after it entered its session when it waited for an earlier
/// request of its thread) ends as abandoned without processing; one still waiting for its session does not count as abandoned. Every end
/// clears the request body on the record, and a request that waits keeps it in its session's queue; a request that waited for its session
/// and ends without waiting again leaves the queue (<see cref="EndInboundRequest"/>).
/// <para>
/// What an attempt changes in Corfedo's data repeats safely: the link request and the run's client message ID are the record's. Its
/// messages to the provider are send steps (<see cref="Sends.SendSteps"/>):
/// </para>
/// <list type="bullet">
/// <item>at least once: a private reply and a link prompt, each recorded right after it is sent;</item>
/// <item>at most once: the pointer to a private reply or link prompt sent elsewhere, and the message that the request could not be answered
/// with its pointer.</item>
/// </list>
/// </summary>
public sealed class InboundRequestHandler(IntegrationRuns runs, OperationInvoker destination, IHostApplicationLifetime lifetime, TimeProvider time)
    : ILeaseHandler<Guid>
{
    public async ValueTask RunAsync(LeaseRun<Guid> run, CancellationToken cancellationToken)
    {
        var claim = await destination.InvokeSystemAsync(new ReadInboundRequest { InboundId = run.Key }, cancellationToken);
        if (claim is null || claim.ProcessingSince <= time.GetUtcNow() - IntegrationInboundSchedule.Abandoned)
        {
            await EndAsync(run, claim is null ? null : IntegrationInboundFailure.Abandoned, null, cancellationToken);
            return;
        }
        var attempt = await AttemptAsync(claim.Request, run.Lease, run.Claim.Failures + 1, InboundProcessingSchedule.ExecutionTimeout, cancellationToken);
        if (attempt.Stopped)
        {
            if (lifetime.ApplicationStopping.IsCancellationRequested) await run.ReleaseAsync(Due.Now, cancellationToken: CancellationToken.None);
        }
        else if (attempt.RetryAfter is { } delay) await run.ReleaseAsync(Due.After(delay), failed: true, CancellationToken.None);
        else await EndAsync(run, attempt.FailureCode is null ? null : IntegrationInboundFailure.ProcessingFailed, attempt.FailureCode, cancellationToken,
            attempt.Waits);
    }

    /// <summary>
    /// Runs the <paramref name="number"/>th attempt, the first being 1, for at most <paramref name="timeout"/>. An attempt that fails and gives
    /// up tells the requester and returns its failure's code; one stopped by its lease or by the stopping process returns stopped.
    /// </summary>
    internal async Task<InboundAttempt> AttemptAsync(RecordedInboundRequest request, Lease<Guid> lease, int number, TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            using var expiry = new CancellationTokenSource(timeout, time);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, expiry.Token);
            try { return await runs.ProcessAsync(request, lease, limit.Token) ? InboundAttempt.Waiting : InboundAttempt.Processed; }
            catch (OperationCanceledException canceled) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("The attempt did not finish within its execution timeout.", canceled);
            }
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested || lifetime.ApplicationStopping.IsCancellationRequested)
        {
            return InboundAttempt.WasStopped;
        }
        catch (Exception error) when (!InboundProcessingSchedule.GivesUp(error, number))
        {
            return new() { RetryAfter = InboundProcessingSchedule.RetryDelays[number - 1] };
        }
        catch (Exception error)
        {
            return new() { FailureCode = await runs.FailedAsync(request, error, cancellationToken) };
        }
    }

    // The source sets no maximum takeovers: a request that keeps losing its holder ends once it counts as abandoned.
    public ValueTask ExhaustedAsync(LeaseRun<Guid> run, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Inbound requests are never exhausted by Corfedo Work.");

    private async Task EndAsync(LeaseRun<Guid> run, IntegrationInboundFailure? failure, string? code, CancellationToken cancellationToken,
        bool waits = false) =>
        await destination.InvokeSystemAsync(new EndInboundRequest { Lease = run.Lease, Failure = failure, FailureCode = code, Waits = waits },
            cancellationToken);
}

/// <summary>
/// How an attempt ended: processed, processed with the request waiting for its session, stopped, to be retried after its delay, or given up
/// with its failure's code.
/// </summary>
internal sealed record InboundAttempt
{
    public static readonly InboundAttempt Processed = new(), Waiting = new() { Waits = true }, WasStopped = new() { Stopped = true };

    public bool Waits { get; init; }
    public bool Stopped { get; init; }
    public TimeSpan? RetryAfter { get; init; }
    public string? FailureCode { get; init; }
}
