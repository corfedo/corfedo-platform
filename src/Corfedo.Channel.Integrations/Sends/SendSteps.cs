using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Runtime.Execution;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Corfedo.Channel.Integrations.Sends;

/// <summary>
/// Inserts the claim of an at-most-once send unless it exists; true when this call inserted it, so only its caller sends. Invoked for the
/// owner's tenant.
/// </summary>
[Operation("integrations.sends.claim", PlatformRole.Integrations)]
public sealed record ClaimIntegrationSend : ITenantSystemOperation<bool>
{
    public required Guid TenantId { get; init; }
    public required Guid OwnerId { get; init; }
    public required string Step { get; init; }
}

/// <summary>Removes the claim of an at-most-once send the provider did not take, so a later attempt sends it. Invoked for the owner's tenant.</summary>
[Operation("integrations.sends.release", PlatformRole.Integrations)]
public sealed record ReleaseIntegrationSend : ITenantSystemOperation<Unit>
{
    public required Guid TenantId { get; init; }
    public required Guid OwnerId { get; init; }
    public required string Step { get; init; }
}

public sealed class IntegrationSendHandlers(CorfedoDbContext db, TimeProvider time)
    : IOperationHandler<ClaimIntegrationSend, bool>, IOperationHandler<ReleaseIntegrationSend, Unit>
{
    public async ValueTask<bool> Handle(ClaimIntegrationSend request, CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO channels.integration_sends ("OwnerId", "Step", "TenantId", "StartedAt")
            VALUES ({request.OwnerId}, {request.Step}, {request.TenantId}, {time.GetUtcNow()})
            ON CONFLICT ("OwnerId", "Step") DO NOTHING
            """, cancellationToken) == 1;

    public async ValueTask<Unit> Handle(ReleaseIntegrationSend request, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM channels.integration_sends
            WHERE "TenantId" = {request.TenantId} AND "OwnerId" = {request.OwnerId} AND "Step" = {request.Step}
            """, cancellationToken);
        return default;
    }
}

/// <summary>
/// The send steps of Integration delivery. No provider deduplicates a message, stream or file it creates, so an attempt that ends without the
/// provider's answer does not know whether the send landed; each send declares its delivery.
/// <list type="bullet">
/// <item><b>At least once:</b> the owner's fenced write records the created ID, or that the send happened, after the call; an attempt that
/// finds no record sends. A lost answer, a crash or a takeover between the call and its record sends it again. The call and the write of
/// its record run on <see cref="Uncancelled"/>.</item>
/// <item><b>At most once</b> (<see cref="AtMostOnceAsync"/>): a claim keyed by the owner and the step is inserted before the call, and only the
/// attempt that inserted it sends. The claim is removed only when the provider answered that it did not take the message; a lost answer,
/// a crash or a takeover loses the send.</item>
/// </list>
/// Shutdown, a lost lease or an attempt's timeout does not cut off a call on <see cref="Uncancelled"/> between the provider's answer and
/// the record; each provider client bounds its call with its own timeout. Edits, deletions and numbered updates of something whose ID is
/// recorded repeat freely.
/// </summary>
public static class SendSteps
{
    /// <summary>
    /// The steps of the at-most-once sends, each under its owner's ID: the notice of a removed link under the removal's event; the message
    /// that a request could not be answered and the pointers to a private reply, a link prompt and that message under the inbound request;
    /// the relay's messages that an answer could not be delivered or was withdrawn under the run.
    /// </summary>
    public const string UnlinkNotice = "unlink_notice", Failed = "failed", ReplyPointer = "reply_pointer", PromptPointer = "prompt_pointer",
        FailedPointer = "failed_pointer", Undelivered = "undelivered", Withdrawn = "withdrawn";

    private const int PointerAttempts = 3;
    private static readonly TimeSpan MaximumPointerPause = TimeSpan.FromSeconds(5);

    /// <summary>The token of a send and of the write of its record.</summary>
    public static CancellationToken Uncancelled => CancellationToken.None;

    /// <summary>
    /// Sends at most once for the owner and step: claims the key, then calls <paramref name="send"/>, which makes the one call that creates
    /// the message; what it needs first, such as a token or a chat's ID, is read before. True when the provider took the message.
    /// <list type="bullet">
    /// <item>An earlier attempt claimed the key: nothing is sent.</item>
    /// <item>A failure <paramref name="notTaken"/> classifies as the provider not having taken the message removes the claim and propagates,
    /// so the caller decides whether to try again; a claim that could not be removed is logged and stays, which loses the send.</item>
    /// <item>Any other failure leaves the outcome unknown: it is logged, the claim stays and the message is not sent again.</item>
    /// </list>
    /// </summary>
    public static async Task<bool> AtMostOnceAsync(OperationInvoker destination, ILogger logger, Guid tenantId, Guid ownerId, string step,
        Func<CancellationToken, Task> send, Func<Exception, bool> notTaken)
    {
        if (!await destination.InvokeSystemAsync(new ClaimIntegrationSend { TenantId = tenantId, OwnerId = ownerId, Step = step }, Uncancelled))
            return false;
        try
        {
            await send(Uncancelled);
            return true;
        }
        catch (Exception error) when (notTaken(error))
        {
            try { await destination.InvokeSystemAsync(new ReleaseIntegrationSend { TenantId = tenantId, OwnerId = ownerId, Step = step }, Uncancelled); }
            catch (Exception releasing)
            {
                logger.LogError(releasing, "The claim of the send {Step} of {OwnerId} was not removed after the provider did not take it; it is not sent again.",
                    step, ownerId);
            }
            throw;
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "The outcome of the send {Step} of {OwnerId} is unknown; it is not sent again.", step, ownerId);
            return false;
        }
    }

    /// <summary>
    /// Sends a pointer to a message that was already sent, at most once for the owner and step, and never fails its caller: the message it
    /// points to must not be sent again for it. A pointer the provider throttles (<paramref name="throttled"/> gives the pause it asks for)
    /// is sent again in place after pauses of at most five seconds, three times in all; one the provider still does not take, that the
    /// attempt's cancellation interrupts or whose claim could not be written is logged and not sent.
    /// </summary>
    public static async Task PointAsync(OperationInvoker destination, ILogger logger, TimeProvider time, Guid tenantId, Guid ownerId, string step,
        Func<CancellationToken, Task> send, Func<Exception, bool> notTaken, Func<Exception, TimeSpan?> throttled, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await AtMostOnceAsync(destination, logger, tenantId, ownerId, step, send, notTaken);
                return;
            }
            catch (Exception error) when (notTaken(error))
            {
                // A pause that has already passed, as a Retry-After date can name, is none.
                var pause = throttled(error) is { } asked ? asked > TimeSpan.Zero ? asked : TimeSpan.Zero : (TimeSpan?)null;
                if (attempt == PointerAttempts || pause is not { } wait || wait > MaximumPointerPause || cancellationToken.IsCancellationRequested)
                {
                    logger.LogInformation("The provider did not take the pointer {Step} of {OwnerId} ({Error}); it is not sent.", step, ownerId, error.Message);
                    return;
                }
                try { await Task.Delay(wait, time, cancellationToken); }
                catch (OperationCanceledException)
                {
                    logger.LogInformation("The attempt ended before the pointer {Step} of {OwnerId} was sent again; it is not sent.", step, ownerId);
                    return;
                }
            }
            catch (Exception error)
            {
                logger.LogWarning(error, "The pointer {Step} of {OwnerId} could not be claimed; it is not sent.", step, ownerId);
                return;
            }
        }
    }

    /// <summary>
    /// Whether an HTTP call failed before its request was sent: the name did not resolve, or the connection or its TLS session was not
    /// established. The provider cannot have taken the message.
    /// </summary>
    public static bool NeverSent(Exception? error) => error is HttpRequestException
    {
        HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError
            or HttpRequestError.ProxyTunnelError
    };
}
