using Corfedo.Channel.Integrations.Sends;
using Corfedo.Channel.Integrations.Links;
using Corfedo.Runtime.Execution;
using Corfedo.Channel.Integrations.Installations;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Snapshots;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Corfedo.Channel.Integrations.Slack.Inbound;

/// <summary>
/// The link prompt of an unlinked Slack user: a message with a Link account button in the app's direct message with them, recorded on the
/// link request with the name Slack shows for them. A request in a direct message is prompted in its thread; a request in a channel is
/// prompted in the direct message, and the requester gets a reply only they see pointing there, at most once. Creating the link and the
/// request's expiry each queue an <see cref="IntegrationLinkPromptUpdate"/>, which rewrites the prompt to say that the account is linked or
/// that the link expired. Slack calls are made only while the installation is eligible; a prompt skipped because the installation stopped being eligible
/// records the installation's reason as why the question was not answered. A rejected bot token requires reauthorization. The notice of a
/// removed link goes to the user's direct message with the app.
/// </summary>
public sealed class SlackLinkPrompts(OperationInvoker destination, SlackWebApi slack,
    SnapshotStore<Guid, IntegrationCredential> credentials, HostingOptions hosting, TimeProvider time, ILogger<SlackLinkPrompts> logger)
{
    public const string LinkPathPrefix = "/link/";
    public const string PromptText = "Link your Corfedo account to ask questions here. The link works for 10 minutes.";
    public const string PointerText = "To ask me here, link your Corfedo account first. I sent you a direct message.";
    public const string LinkedText = "Your Corfedo account is linked. Ask your question again.";
    public const string ExpiredText = "This link expired. Send me a message to get a new one.";
    public const string LinkButton = "Link account", DirectMessageButton = "Open direct message";

    /// <summary>
    /// Prompts the user once per inbound record: the request's ID is the record's. The prompt is sent at least once
    /// (<see cref="SendSteps"/>): it is recorded right after it is posted, with its expiry update and the request's reply record, so a failed
    /// post is retried with the message and a redelivered message posts nothing; a post whose record was lost, or two attempts on one message
    /// at once, may post it twice with the same link, and the first record wins. The pointer in the channel follows the record and is sent
    /// at most once: a pointer Slack does not take is not sent, and the request is not retried for it; a rejected bot token still requires
    /// reauthorization.
    /// </summary>
    public async Task PromptAsync(Guid inboundId, IntegrationInstallation installation, string user, string channel, string? thread,
        CancellationToken cancellationToken)
    {
        if (await destination.InvokeSystemAsync(new PrepareLinkPrompt { TenantId = installation.TenantId, InboundId = inboundId },
                cancellationToken) is not { } slug)
            return;
        if (await TokenAsync(installation.TenantId, installation.InstallationId, cancellationToken) is not { } token)
        {
            await destination.InvokeSystemAsync(new RecordIneligible { TenantId = installation.TenantId, InboundId = inboundId, InstallationId = installation.InstallationId }, cancellationToken);
            return;
        }
        var link = new SlackButton { Text = LinkButton, Url = new Uri(hosting.WorkspaceOrigin(slug), LinkPathPrefix + inboundId.ToString("D")) };
        var direct = channel.StartsWith('D');
        var pointer = direct ? null : new SlackButton
        {
            Text = DirectMessageButton,
            Url = await destination.InvokeSystemAsync(new DirectMessageAddress { Installation = installation }, cancellationToken)
        };
        string name;
        SlackPostedMessage prompt;
        try
        {
            name = await slack.UserNameAsync(token, user, cancellationToken);
            prompt = await slack.PostNoticeAsync(token, direct ? channel : user, direct ? thread : null, PromptText, link, SendSteps.Uncancelled);
        }
        catch (SlackCallFailure failure) when (failure.TokenRejected)
        {
            await destination.InvokeSystemAsync(new RequireSlackReauthorization { TenantId = installation.TenantId, InstallationId = installation.InstallationId }, cancellationToken);
            return;
        }
        await destination.InvokeSystemAsync(new RecordLinkPrompt
        {
            TenantId = installation.TenantId, InboundId = inboundId, InstallationId = installation.InstallationId, UserId = user, DisplayName = name,
            PromptChannelId = prompt.Channel, PromptMessageId = prompt.Ts
        }, SendSteps.Uncancelled);
        if (pointer is null) return;
        var rejected = false;
        await SlackSends.PointAsync(destination, logger, time, installation.TenantId, inboundId, SendSteps.PromptPointer, async send =>
        {
            try { await slack.PostEphemeralAsync(token, channel, user, PointerText, thread, send, pointer); }
            catch (SlackCallFailure failure) when (failure.TokenRejected)
            {
                rejected = true;
                throw;
            }
        }, cancellationToken);
        if (rejected)
            await destination.InvokeSystemAsync(new RequireSlackReauthorization { TenantId = installation.TenantId, InstallationId = installation.InstallationId }, cancellationToken);
    }

    /// <summary>
    /// Rewrites a request's prompt: linked once the request was used or its user is linked in the installation, otherwise expired, since the
    /// only other update is the one scheduled for the expiry. A prompt Slack no longer has stays as it is.
    /// </summary>
    public async Task UpdateAsync(LinkPromptState request, CancellationToken cancellationToken)
    {
        if (await TokenAsync(request.TenantId, request.InstallationId, cancellationToken) is not { } token) return;
        try
        {
            await slack.UpdateNoticeAsync(token, request.PromptChannelId, request.PromptMessageId, request.Linked ? LinkedText : ExpiredText, null, cancellationToken);
        }
        catch (SlackCallFailure failure) when (failure.TokenRejected)
        {
            await destination.InvokeSystemAsync(new RequireSlackReauthorization { TenantId = request.TenantId, InstallationId = request.InstallationId }, cancellationToken);
        }
        catch (SlackCallFailure failure) when (failure.ErrorCode is "message_not_found" or "channel_not_found") { }
    }

    /// <summary>
    /// Posts the notice of a removed link in the app's direct message with the user, at most once per removal (<paramref name="eventId"/>,
    /// <see cref="SendSteps"/>). A notice Slack did not take is sent again later when the failure is transient, as a rate limit is; any
    /// other refusal is logged and not repeated, and a rejected bot token requires reauthorization. A notice whose outcome is unknown, as
    /// after a lost answer, is not sent again.
    /// </summary>
    public async Task NotifyUnlinkedAsync(IntegrationCredential installation, Guid eventId, string user, string text, CancellationToken cancellationToken)
    {
        if (installation.BotToken is not { } token) return;
        try
        {
            await SlackSends.AtMostOnceAsync(destination, logger, installation.TenantId, eventId, SendSteps.UnlinkNotice,
                send => slack.PostNoticeAsync(token, user, null, text, null, send));
        }
        catch (SlackCallFailure failure) when (failure.TokenRejected)
        {
            await destination.InvokeSystemAsync(new RequireSlackReauthorization { TenantId = installation.TenantId, InstallationId = installation.InstallationId }, cancellationToken);
        }
        catch (SlackCallFailure failure) when (!failure.Transient)
        {
            logger.LogInformation("Slack refused the notice of a removed link in installation {InstallationId} ({ErrorCode}).", installation.InstallationId,
                failure.ErrorCode);
        }
    }

    /// <summary>The address from which Slack opens the app's direct message (https://docs.slack.dev/interactivity/deep-linking-to-your-app).</summary>
    internal static async Task<Uri> DirectMessageAsync(CorfedoDbContext db, IntegrationInstallation installation, CancellationToken cancellationToken)
    {
        var app = await db.SlackApps.AsNoTracking().Where(x => x.AppId == installation.AppId).Select(x => x.SlackAppId).SingleAsync(cancellationToken);
        return new Uri($"https://slack.com/app_redirect?app={Uri.EscapeDataString(app ?? "")}&team={Uri.EscapeDataString(installation.ExternalWorkspaceId)}");
    }

    // The bot token while the installation is eligible; null once it is not, so the call is skipped.
    private async Task<string?> TokenAsync(Guid tenantId, Guid installationId, CancellationToken cancellationToken) =>
        (await credentials.EligibleAsync(tenantId, installationId, cancellationToken))?.BotToken;
}
