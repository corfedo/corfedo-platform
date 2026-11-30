using System.Net;
using Corfedo.Channel.Integrations.Sends;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Runtime.Execution;
using Microsoft.Extensions.Logging;

namespace Corfedo.Channel.Integrations.Teams;

/// <summary>The outcome of a send to Teams, and the at-most-once sends (<see cref="SendSteps"/>) that classify by it.</summary>
public static class TeamsSends
{
    private static readonly TimeSpan ThrottlePause = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Whether Teams did not take a send: the Bot Connector refused it with a 3xx or 4xx, throttling included, Entra gave no token for it, or
    /// the request was never sent (<see cref="SendSteps.NeverSent"/>). A 5xx may come after the message was forwarded, so its outcome is
    /// unknown, as is a call that timed out or whose answer could not be read.
    /// </summary>
    public static bool NotTaken(Exception error) =>
        error is TeamsRefusal { Status: >= HttpStatusCode.MultipleChoices and < HttpStatusCode.InternalServerError } or TeamsEntraFailure
        || SendSteps.NeverSent(error);

    /// <summary>Sends at most once for the owner and step (<see cref="SendSteps.AtMostOnceAsync"/>).</summary>
    public static Task<bool> AtMostOnceAsync(OperationInvoker destination, ILogger logger, Guid tenantId, Guid ownerId, string step,
        Func<CancellationToken, Task> send) => SendSteps.AtMostOnceAsync(destination, logger, tenantId, ownerId, step, send, NotTaken);

    /// <summary>Sends a pointer at most once, again in place while Teams throttles it (<see cref="SendSteps.PointAsync"/>).</summary>
    public static Task PointAsync(OperationInvoker destination, ILogger logger, TimeProvider time, Guid tenantId, Guid ownerId, string step,
        Func<CancellationToken, Task> send, CancellationToken cancellationToken) =>
        SendSteps.PointAsync(destination, logger, time, tenantId, ownerId, step, send, NotTaken,
            error => error is TeamsRefusal { Status: HttpStatusCode.TooManyRequests } refusal ? refusal.RetryAfter ?? ThrottlePause : null, cancellationToken);
}
