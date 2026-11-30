using System.Net;
using Corfedo.Channel.Integrations.Sends;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Runtime.Execution;
using Microsoft.Extensions.Logging;

namespace Corfedo.Channel.Integrations.Slack;

/// <summary>The outcome of a send to Slack, and the at-most-once sends (<see cref="SendSteps"/>) that classify by it.</summary>
public static class SlackSends
{
    private static readonly TimeSpan RateLimitPause = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Whether Slack did not take a send: it answered with an error, a rate limit included, or with an HTTP 3xx or 4xx status, or the request
    /// was never sent (<see cref="SendSteps.NeverSent"/>). Slack documents that part of an operation may have succeeded before
    /// <c>internal_error</c> or <c>fatal_error</c>, so their outcome is unknown, as is a call that timed out, got an HTTP 5xx status, whose
    /// answer could not be read, or whose answer names no error of Slack's: an empty code, <c>unknown</c> from SlackNet or <c>error</c> from
    /// the client.
    /// </summary>
    public static bool NotTaken(Exception error) => error is SlackCallFailure failure
        && ((!string.IsNullOrWhiteSpace(failure.ErrorCode)
                && failure.ErrorCode is not (SlackCallFailure.Unreachable or "internal_error" or "fatal_error" or "unknown" or "error"))
            || (failure.InnerException is HttpRequestException http
                && (SendSteps.NeverSent(http) || http.StatusCode is >= HttpStatusCode.MultipleChoices and < HttpStatusCode.InternalServerError)));

    /// <summary>Sends at most once for the owner and step (<see cref="SendSteps.AtMostOnceAsync"/>).</summary>
    public static Task<bool> AtMostOnceAsync(OperationInvoker destination, ILogger logger, Guid tenantId, Guid ownerId, string step,
        Func<CancellationToken, Task> send) => SendSteps.AtMostOnceAsync(destination, logger, tenantId, ownerId, step, send, NotTaken);

    /// <summary>Sends a pointer at most once, again in place while Slack rate limits it (<see cref="SendSteps.PointAsync"/>).</summary>
    public static Task PointAsync(OperationInvoker destination, ILogger logger, TimeProvider time, Guid tenantId, Guid ownerId, string step,
        Func<CancellationToken, Task> send, CancellationToken cancellationToken) =>
        SendSteps.PointAsync(destination, logger, time, tenantId, ownerId, step, send, NotTaken,
            error => error is SlackCallFailure { ErrorCode: SlackCallFailure.RateLimited } failure ? failure.RetryAfter ?? RateLimitPause : null,
            cancellationToken);
}
