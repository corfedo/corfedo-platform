using Corfedo.Features.Integrations.Inbox;

namespace Corfedo.Channel.Integrations.Inbound.Processing;

/// <summary>
/// How long the integrations role tries to process a recorded request: each attempt runs for at most <see cref="ExecutionTimeout"/>, and a
/// transient failure, a timed-out attempt included, is retried after each of <see cref="RetryDelays"/>, so a request is answered within a few
/// minutes or not at all. <see cref="Longest"/> is the most time from the first attempt's start to the last one's end; it ends a minute before
/// a request without a result counts as abandoned (<see cref="IntegrationInboundSchedule.Abandoned"/>).
/// </summary>
public static class InboundProcessingSchedule
{
    public static readonly TimeSpan ExecutionTimeout = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)];
    public static readonly TimeSpan Longest = RetryDelays.Aggregate(ExecutionTimeout * (RetryDelays.Length + 1), (total, delay) => total + delay);

    /// <summary>
    /// Whether processing gives up after this failure of its attempt, the first being 1. Slack unreachable, rate limited or reporting a
    /// server-side error counts as transient, as <see cref="Corfedo.Runtime.Scheduling.TransientFailures.Is"/> decides, and so
    /// does a timed-out attempt; a run already in progress in the request's thread does not: it may run for many minutes.
    /// </summary>
    public static bool GivesUp(Exception error, int attempt) =>
        !Corfedo.Runtime.Scheduling.TransientFailures.Is(error) || attempt > RetryDelays.Length;
}
