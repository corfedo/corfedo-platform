using System.Globalization;
using Corfedo.Channel.Integrations.Inbound;
using Corfedo.Channel.Integrations.Inbound.Processing;
using Corfedo.Channel.Integrations.Installations;
using Corfedo.Channel.Integrations.Sends;
using Corfedo.Channel.Integrations.Sessions;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Conversations;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Snapshots;
using Corfedo.Work;
using Microsoft.Extensions.Logging;
using IntegrationInboundKind = Corfedo.Contracts.Integrations.IntegrationInboundKind;
using IntegrationReplyReason = Corfedo.Data.Entities.Integrations.IntegrationReplyReason;

namespace Corfedo.Channel.Integrations.Teams.Inbound;

/// <summary>
/// Processes Teams' recorded activities in the integrations role. An activity resolves its installation by app and Entra tenant; an unknown
/// installation, or one that is not eligible (<see cref="IntegrationCredential"/>) when the activity is processed, starts no work.
/// <c>installationUpdate</c> and <c>conversationUpdate</c> go to <see cref="TeamsLifecycle"/>; every recorded message is a question, as ingress
/// classified it.
/// <list type="bullet">
/// <item>A question from a linked user, by the Entra object ID Teams sends for them, starts a run as that user in the conversation bound to the
/// Teams conversation, one request at a time per conversation whoever asks (<see cref="IntegrationSessionHandlers"/>); its delivery goes to the relay,
/// whose stream or progress message shows the requester that the question arrived.
/// An unlinked user gets a link prompt (<see cref="TeamsLinkPrompts"/>). The agent's mention is not part of the question.</item>
/// <item>A Teams conversation is a channel thread, a group chat, a Copilot conversation or a personal chat. Where the installation answers
/// personal chats in threads (<see cref="TeamsInstallation.PersonalChatThreads"/>), each top-level message of a personal chat that names its
/// thread is a conversation of its own, which the replies in its thread continue (<see cref="TeamsActivity.Key"/>); the threads of one chat
/// are answered side by side.</item>
/// <item>Personal chats and Copilot conversations are always answered. A channel mention is answered when the installation answers in every
/// channel, or in the selected ones and that channel is selected; a group chat only when it answers everywhere, since group chats cannot be
/// selected. Otherwise the requester is told where Corfedo answers. Nothing is answered where the agent was removed.</item>
/// <item>An installation without a profile, a profile that was deleted or the requester may not use, and a start refused by a spending limit get
/// a reply naming the reason, and the conversation is released.</item>
/// </list>
/// Replies are private (<see cref="TeamsReplies"/>), sent once per inbound record and recorded with their reason. A question left without an
/// answer or a reply records why (<see cref="IntegrationInboundUnanswered"/>).
/// </summary>
public sealed class TeamsInbound(OperationInvoker destination, TeamsLifecycle lifecycle, TeamsLinkPrompts prompts, TeamsReplies replies,
    IIntegrationAgentRuns runs, SnapshotStore<Guid, IntegrationCredential> credentials, ILogger<TeamsInbound> logger)
{
    public const string DirectMessagesOnlyText = "I answer only in a 1:1 chat with me.";
    public const string OtherChannelText =
        "I don't answer in this channel. Chat with me 1:1, or ask a Corfedo administrator to add this channel.";
    public const string GroupChatText = "I don't answer in group chats. Chat with me 1:1.";
    public const string NoProfileText = "I can't answer yet. Ask a Corfedo administrator to finish setting me up.";
    public const string ProfileUnavailableText = "I can't answer you. Ask a Corfedo administrator to check your access.";
    public const string FailedText = "Something went wrong and I couldn't answer. Try asking again.";
    public const int MaximumTextLength = 32_000;

    public async Task<bool> ProcessAsync(RecordedInboundRequest message, Lease<Guid> lease, CancellationToken cancellationToken)
    {
        if (message.Kind != IntegrationInboundKind.Activity || TeamsActivity.Parse(message.Payload) is not { } activity
            || await ResolveAsync(message, activity, cancellationToken) is not { } installation)
            return false;

        if (await credentials.EligibleAsync(installation.TenantId, installation.InstallationId, cancellationToken) is not { } credential)
        {
            logger.LogInformation("Teams activity {InboundId} of installation {InstallationId} is not eligible; it starts no work.",
                message.InboundId, installation.InstallationId);
            if (activity.Type == "message")
            {
                await destination.InvokeSystemAsync(new RecordIneligible
                {
                    TenantId = installation.TenantId,
                    InboundId = message.InboundId,
                    InstallationId = installation.InstallationId
                }, cancellationToken);
            }
            return false;
        }
        if (activity.Type is "installationUpdate" or "conversationUpdate")
        {
            await lifecycle.HandleAsync(installation, activity, cancellationToken);
            return false;
        }

        return activity.Type == "message"
            && await RequestAsync(message, lease, await PlacedAsync(installation, activity, cancellationToken), installation, credential,
                cancellationToken);
    }

    private async Task<bool> RequestAsync(RecordedInboundRequest message, Lease<Guid> lease, TeamsActivity activity,
        IntegrationInstallation installation, IntegrationCredential credential, CancellationToken cancellationToken)
    {
        if (TeamsLifecycle.Membership(activity) is { } membership && await destination.InvokeSystemAsync(new TeamsConversationRemoved
            {
                TenantId = installation.TenantId,
                InstallationId = installation.InstallationId,
                ConversationId = membership.Id
            }, cancellationToken))
        {
            logger.LogInformation("Teams request {InboundId} came from a {Kind} the agent was removed from; it gets no answer.",
                message.InboundId, membership.Kind);
            await destination.InvokeSystemAsync(
                new RecordUnanswered { InboundId = message.InboundId, Reason = IntegrationUnansweredReason.CannotPost }, cancellationToken);
            return false;
        }
        if (Refusal(activity, installation) is { } refusal)
        {
            await replies.ReplyOnceAsync(message.InboundId, installation, activity, refusal.Reason, refusal.Text, cancellationToken);
            return false;
        }
        // A sender without an Entra object ID, such as a user of another organization, cannot be linked.
        if (activity.FromAadObjectId is not { } user)
        {
            await destination.InvokeSystemAsync(
                new RecordUnanswered { InboundId = message.InboundId, Reason = IntegrationUnansweredReason.CannotPost }, cancellationToken);
            return false;
        }

        // The requester: an unlinked user gets a link prompt.
        var actor = await destination.InvokeSystemAsync(new FindRequester
        {
            TenantId = installation.TenantId,
            InstallationId = installation.InstallationId,
            ExternalUserId = user
        }, cancellationToken);
        if (actor is null)
        {
            await prompts.PromptAsync(message.InboundId, installation, activity, user, cancellationToken);
            return false;
        }

        var text = TeamsActivity.Question(message.Payload, installation.BotUserId, MaximumTextLength);
        if (text.Length == 0)
        {
            await destination.InvokeSystemAsync(
                new RecordUnanswered { InboundId = message.InboundId, Reason = IntegrationUnansweredReason.EmptyQuestion }, cancellationToken);
            return false;
        }
        if (credential.ProfileId is not { } profile)
        {
            await replies.ReplyOnceAsync(message.InboundId, installation, activity, IntegrationReplyReason.NoProfile, NoProfileText,
                cancellationToken);
            return false;
        }

        var (channel, thread) = activity.Key;
        var session = new IntegrationSessionKey
        {
            TenantId = installation.TenantId,
            InstallationId = installation.InstallationId,
            ChannelId = channel,
            ThreadId = thread
        };
        if (!await destination.InvokeSystemAsync(new EnterIntegrationSession
            {
                Session = session,
                Lease = lease,
                AppId = message.AppId,
                Payload = message.Payload
            }, cancellationToken))
            return true;

        // The run, in the conversation bound to the thread.
        var bound = new ExternalThread
        {
            InstallationId = installation.InstallationId,
            ChannelId = channel,
            ThreadId = thread,
            ActorId = actor.Value
        };
        StartAgentRunResponse started;
        try
        {
            started = await runs.StartAsync(Actor(installation.TenantId, installation.InstallationId, actor.Value), new StartAgentRunRequest
            {
                ClientMessageId = message.InboundId,
                Text = text,
                ProfileId = profile,
                ConversationId = await destination.InvokeSystemAsync(new FindConversationBinding
                {
                    TenantId = installation.TenantId,
                    Thread = bound,
                    AccessRevision = installation.AccessRevision
                }, cancellationToken)
            }, cancellationToken);
        }
        catch (OperationFailure failure) when (failure.Code == FailureCode.Unauthenticated)
        {
            logger.LogInformation(
                "The installation of Teams request {InboundId} stopped being eligible before its run started; it starts no work.",
                message.InboundId);
            await destination.InvokeSystemAsync(new LeaveIntegrationSession { Session = session, Lease = lease }, cancellationToken);
            await destination.InvokeSystemAsync(
                new RecordUnanswered { InboundId = message.InboundId, Reason = IntegrationUnansweredReason.InstallationInactive }, cancellationToken);
            return false;
        }

        // The session admits a conversation's next request only after its run ended; a run still in progress, or an inbound ID that started
        // another request, fails the request as a failure that is not transient.
        if (started.Outcome == StartAgentRunOutcome.ConversationBusy)
            throw new OperationFailure(FailureCode.Conflict, "A run of this conversation is in progress.");
        if (started.Outcome == StartAgentRunOutcome.ClientMessageConflict)
            throw new OperationFailure(FailureCode.Conflict, "The inbound message started another request.");
        if (started is not { Outcome: StartAgentRunOutcome.Started, RunId: { } run, ConversationId: { } conversation })
        {
            if (started.Outcome == StartAgentRunOutcome.ProfileUnavailable)
                await replies.ReplyOnceAsync(message.InboundId, installation, activity, IntegrationReplyReason.ProfileUnavailable,
                    ProfileUnavailableText, cancellationToken);
            else if (started.Limit is { } limit)
                await replies.ReplyOnceAsync(message.InboundId, installation, activity, IntegrationReplyReason.SpendingLimit,
                    (limit.Scope == AiLimitScope.Tenant
                        ? "Your workspace has reached its monthly AI spending limit."
                        : "You have reached your monthly AI spending limit.")
                    + $" It resets on {limit.ResetsAt.UtcDateTime.ToString("MMMM d", CultureInfo.InvariantCulture)}.", cancellationToken);
            await destination.InvokeSystemAsync(new LeaveIntegrationSession { Session = session, Lease = lease }, cancellationToken);
            return false;
        }

        // The relay delivers the run's answer to the conversation.
        await destination.InvokeSystemAsync(new OpenTeamsDelivery
        {
            TenantId = installation.TenantId,
            InstallationId = installation.InstallationId,
            AccessRevision = installation.AccessRevision,
            InboundId = message.InboundId,
            ActorId = actor.Value,
            RunId = run,
            ConversationId = conversation,
            AfterSequence = started.AfterSequence,
            ChannelId = channel,
            ThreadId = thread,
            RecipientUserId = activity.FromId,
            RecipientName = activity.FromName,
            RequestActivityId = activity.Id,
            ServiceUrl = activity.ServiceUrl.AbsoluteUri,
            Kind = activity.Kind,
            TeamId = activity.TeamId
        }, cancellationToken);
        return false;
    }

    /// <summary>
    /// Tells the requester of a question whose processing gave up that it could not be answered, at most once per request
    /// (<see cref="SendSteps"/>) and as far as Teams accepts it; its pointer follows, at most once. The claim covers the whole private
    /// reply, so a failed lookup of the 1:1 chat after a refused targeted message also leaves the outcome unknown. An activity that is not
    /// a question tells nobody.
    /// </summary>
    public async Task FailedAsync(RecordedInboundRequest message, CancellationToken cancellationToken)
    {
        if (message.Kind != IntegrationInboundKind.Activity || TeamsActivity.Parse(message.Payload) is not { Type: "message" } activity
            || await ResolveAsync(message, activity, cancellationToken) is not { } installation
            || await credentials.EligibleAsync(installation.TenantId, installation.InstallationId, cancellationToken) is null)
            return;

        var placed = await PlacedAsync(installation, activity, cancellationToken);
        string? pointer = null;
        try
        {
            await TeamsSends.AtMostOnceAsync(destination, logger, installation.TenantId, message.InboundId, SendSteps.Failed,
                async send => pointer = (await replies.SendPrivateAsync(installation, placed, FailedText, send)).Pointer);
        }
        catch (Exception error) when (error is TeamsRefusal or TeamsEntraFailure)
        {
            logger.LogInformation("Teams did not take the reply that request {InboundId} could not be answered.", message.InboundId);
        }
        await replies.PointAsync(message.InboundId, SendSteps.FailedPointer, installation, placed, pointer, cancellationToken);
    }

    // A personal chat message keeps its thread only where the installation answers personal chats in threads; elsewhere the chat is one
    // conversation whatever its messages name.
    private async Task<TeamsActivity> PlacedAsync(IntegrationInstallation installation, TeamsActivity activity,
        CancellationToken cancellationToken) =>
        activity.Thread is null || await destination.InvokeSystemAsync(new TeamsPersonalChatThreads
        {
            TenantId = installation.TenantId,
            InstallationId = installation.InstallationId
        }, cancellationToken) ? activity : activity with { Thread = null };

    internal static IntegrationActor Actor(Guid tenantId, Guid installationId, Guid actor) => new()
    {
        TenantId = tenantId,
        InstallationId = installationId,
        ActorId = actor,
        ClientName = IntegrationProviders.Teams
    };

    // Where the installation does not answer, the requester is told where it does; personal chats and Copilot conversations are always
    // answered.
    private static (IntegrationReplyReason Reason, string Text)? Refusal(TeamsActivity activity, IntegrationInstallation installation) =>
        (activity.Kind, installation.ChannelMode) switch
        {
            (TeamsConversationKind.Personal or TeamsConversationKind.Copilot, _) => null,
            (_, IntegrationChannelMode.All) => null,
            (TeamsConversationKind.Channel, IntegrationChannelMode.Selected)
                when installation.Channels.Any(x => x.Id == activity.ChannelId) => null,
            (TeamsConversationKind.Channel, IntegrationChannelMode.Selected) => (IntegrationReplyReason.ChannelNotSelected, OtherChannelText),
            (TeamsConversationKind.GroupChat, IntegrationChannelMode.Selected) => (IntegrationReplyReason.ChannelNotSelected, GroupChatText),
            _ => (IntegrationReplyReason.DirectMessagesOnly, DirectMessagesOnlyText)
        };

    private async Task<IntegrationInstallation?> ResolveAsync(RecordedInboundRequest message, TeamsActivity activity,
        CancellationToken cancellationToken)
    {
        var installation = await destination.InvokeSystemAsync(
            new ResolveInstallation { AppId = message.AppId, ExternalWorkspaceId = activity.TenantId.ToString("D") },
            cancellationToken: cancellationToken);
        if (installation is null || string.Equals(activity.FromId, installation.BotUserId, StringComparison.OrdinalIgnoreCase)
            || (message.TenantId is { } tenant && tenant != installation.TenantId))
        {
            logger.LogInformation("Teams activity {InboundId} of Entra tenant {Tenant} has no installation of app {AppId}; it starts no work.",
                message.InboundId, activity.TenantId, message.AppId);
            return null;
        }
        return installation;
    }
}
