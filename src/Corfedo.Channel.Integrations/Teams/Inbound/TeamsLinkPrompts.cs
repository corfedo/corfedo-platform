using Corfedo.Channel.Integrations.Inbound;
using Corfedo.Channel.Integrations.Installations;
using Corfedo.Channel.Integrations.Links;
using Corfedo.Channel.Integrations.Sends;
using Corfedo.Channel.Integrations.Teams.Credentials;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Snapshots;
using Microsoft.Extensions.Logging;

namespace Corfedo.Channel.Integrations.Teams.Inbound;

/// <summary>
/// The link prompt of an unlinked Teams user: a private reply (<see cref="TeamsReplies"/>) with a Link account link, recorded on the link
/// request with the user's Entra object ID, the name the activity gives for them, where it was sent and whether it is a targeted message.
/// Creating the link and the request's expiry each queue an <see cref="IntegrationLinkPromptUpdate"/>, which edits the prompt to say that the
/// account is linked or that the link expired. A prompt that could not be sent records why the question was not answered. The notice of a
/// removed link goes to the user's 1:1 chat with the app.
/// </summary>
public sealed class TeamsLinkPrompts(OperationInvoker destination, TeamsReplies replies, TeamsConnector teams, TeamsAppTokens tokens,
    SnapshotStore<Guid, IntegrationCredential> credentials, HostingOptions hosting, ILogger<TeamsLinkPrompts> logger)
{
    public const string PromptText = "Link your Corfedo account to ask questions here. The link works for 10 minutes.";
    public const string LinkedText = "Your Corfedo account is linked. Ask your question again.";
    public const string ExpiredText = "This link expired. Send me a message to get a new one.";
    public const string LinkButton = "Link account";

    /// <summary>
    /// Prompts the user once per inbound record: the request's ID is the record's. The prompt is sent at least once
    /// (<see cref="SendSteps"/>): it is recorded right after it is sent, with its expiry update and the request's reply record, so a failed
    /// send is retried with the record and a redelivered record sends nothing; a send whose record was lost is sent again. Its pointer follows
    /// the record, at most once.
    /// </summary>
    public async Task PromptAsync(Guid inboundId, IntegrationInstallation installation, TeamsActivity activity, string userId, CancellationToken cancellationToken)
    {
        if (await destination.InvokeSystemAsync(new PrepareLinkPrompt { TenantId = installation.TenantId, InboundId = inboundId }, cancellationToken)
            is not { } slug)
            return;
        var link = new Uri(hosting.WorkspaceOrigin(slug), "/link/" + inboundId.ToString("D"));
        var (post, pointer) = await replies.SendPrivateAsync(installation, activity, Text(PromptText, link), cancellationToken);
        if (post is null)
            await destination.InvokeSystemAsync(new RecordUnanswered { InboundId = inboundId, Reason = IntegrationUnansweredReason.CannotPost }, cancellationToken);
        else
            await destination.InvokeSystemAsync(new RecordTeamsLinkPrompt
            {
                Prompt = new()
                {
                    TenantId = installation.TenantId, InboundId = inboundId, InstallationId = installation.InstallationId, UserId = userId,
                    DisplayName = activity.FromName, PromptChannelId = post.ConversationId, PromptMessageId = post.ActivityId ?? ""
                },
                TeamsUserId = activity.FromId, ServiceUrl = activity.ServiceUrl.AbsoluteUri, Targeted = post.Targeted
            }, SendSteps.Uncancelled);
        await replies.PointAsync(inboundId, SendSteps.PromptPointer, installation, activity, pointer, cancellationToken);
    }

    /// <summary>
    /// Edits a request's prompt: linked once the request was used or its user is linked in the installation, otherwise expired. A prompt Teams no
    /// longer has, or that it does not let the agent edit, stays as it is; so does one without an activity ID.
    /// </summary>
    public async Task UpdateAsync(LinkPromptState request, CancellationToken cancellationToken)
    {
        if (request.PromptMessageId.Length == 0
            || await destination.InvokeSystemAsync(new GetTeamsLinkPrompt { TenantId = request.TenantId, RequestId = request.RequestId }, cancellationToken)
                is not { } prompt
            || await credentials.EligibleAsync(request.TenantId, request.InstallationId, cancellationToken) is not { } installation
            || await tokens.ForAsync(installation.AppId, cancellationToken) is not { } access)
            return;
        try
        {
            await teams.UpdateAsync(access.Token, new Uri(prompt.ServiceUrl), request.PromptChannelId, request.PromptMessageId,
                TeamsReplies.Message(request.Linked ? LinkedText : ExpiredText), prompt.Targeted, cancellationToken);
        }
        catch (TeamsRefusal refusal) when (refusal.Status is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Forbidden || refusal.Removed) { }
    }

    /// <summary>
    /// Sends the notice of a removed link to the user's 1:1 chat with the app, at the address recorded when they linked; a user without one gets
    /// none. The chat is looked up first, and the notice is then sent at most once per removal (<paramref name="eventId"/>,
    /// <see cref="SendSteps"/>). Teams throttling the notice, Teams failing or not reached in time for the lookup, and Entra failing
    /// transiently, are thrown as the destination being unavailable, so the notice is sent later; any other refusal is logged and not
    /// repeated. A notice whose outcome is unknown, as after a lost answer or a server error, is not sent again.
    /// </summary>
    public async Task NotifyUnlinkedAsync(IntegrationCredential installation, Guid eventId, string user, string text, CancellationToken cancellationToken)
    {
        if (await destination.InvokeSystemAsync(new GetTeamsUserAddress
            {
                TenantId = installation.TenantId, InstallationId = installation.InstallationId, ExternalUserId = user
            }, cancellationToken) is not { } address)
        {
            logger.LogInformation("Teams installation {InstallationId} has no address for the notice of a removed link.", installation.InstallationId);
            return;
        }
        try
        {
            if (await tokens.ForAsync(installation.AppId, cancellationToken) is not { } access) return;
            var chat = await teams.PersonalChatAsync(access.Token, address.ServiceUrl, access.ApplicationId, address.UserId, address.EntraTenantId,
                cancellationToken);
            await TeamsSends.AtMostOnceAsync(destination, logger, installation.TenantId, eventId, SendSteps.UnlinkNotice,
                send => teams.SendAsync(access.Token, address.ServiceUrl, chat, TeamsReplies.Message(text), false, send));
        }
        catch (TeamsRefusal refusal) when (refusal.Status is System.Net.HttpStatusCode.TooManyRequests || (int)refusal.Status >= 500)
        {
            throw new OperationFailure(FailureCode.Unavailable, $"Teams did not take the notice of a removed link now ({(int)refusal.Status}).");
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new OperationFailure(FailureCode.Unavailable, $"Teams was not reached with the notice of a removed link ({error.GetType().Name}).");
        }
        catch (TeamsEntraFailure failure) when (failure.Transient)
        {
            throw new OperationFailure(FailureCode.Unavailable, $"Microsoft Entra did not issue the app's token now ({failure.Code}).");
        }
        catch (Exception error) when (error is TeamsRefusal or TeamsEntraFailure)
        {
            logger.LogInformation("Teams refused the notice of a removed link in installation {InstallationId} ({Error}).", installation.InstallationId,
                error.Message);
        }
    }

    private static string Text(string text, Uri link) => $"{text}\n\n[{LinkButton}]({link.AbsoluteUri})";
}
