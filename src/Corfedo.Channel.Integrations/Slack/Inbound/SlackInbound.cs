using Corfedo.Channel.Integrations.Inbound;
using Corfedo.Channel.Integrations.Inbound.Processing;
using Corfedo.Runtime.Execution;
using System.Globalization;
using System.Text.Json.Nodes;
using Corfedo.Features.Integrations.Conversations;
using Corfedo.Channel.Integrations.Installations;
using Corfedo.Channel.Integrations.Sends;
using Corfedo.Channel.Integrations.Sessions;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Integrations;
using IntegrationInboundKind = Corfedo.Contracts.Integrations.IntegrationInboundKind;
using IntegrationReplyReason = Corfedo.Data.Entities.Integrations.IntegrationReplyReason;
using Corfedo.Features.Integrations.Slack;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Runtime.Snapshots;
using Corfedo.Work;
using Microsoft.Extensions.Logging;

namespace Corfedo.Channel.Integrations.Slack.Inbound;

/// <summary>
/// Processes Slack's recorded inbound requests in the integrations role. Events resolve their installation by app and team; an unknown
/// installation, or one that is not eligible (<see cref="IntegrationCredential"/>) when the request is processed, starts no work. Questions
/// are the requests <see cref="SlackRequests.Question"/> names, as ingress recorded them. Lifecycle events go to <see cref="SlackLifecycle"/>.
/// Every Slack call reads the installation's credential first and is skipped once it is no longer eligible.
/// <list type="bullet">
/// <item>A direct message or a mention from a linked user starts a run as that user in the conversation bound to the thread, one request at
/// a time per thread (<see cref="IntegrationSessionHandlers"/>); its delivery records go to the relay. An unlinked user gets a link prompt
/// (<see cref="SlackLinkPrompts"/>).</item>
/// <item>A mention in a channel, including one shared with other organisations, is answered when the installation answers in every channel,
/// or in the selected ones and that channel is selected; otherwise the requester is pointed to the direct message.</item>
/// <item>An installation without a profile, a profile that was deleted or the requester may not use, and a start refused by a spending limit
/// get a reply naming the reason, and the thread is released.</item>
/// <item>Each request checks the bot scopes its handling needs (<see cref="SlackManifest"/>) against those the installation was granted
/// before calling Slack: without one, the requester gets a reply that the app needs new permissions, and without <c>chat:write</c> nothing
/// can be posted, so the request is only logged. Suggested prompts are skipped without <c>assistant:write</c>.</item>
/// <item><c>agent_session_stopped</c> by the requester of the thread's current run cancels it; opening the Messages tab sets the suggested
/// prompts.</item>
/// </list>
/// Replies only the requester sees are posted once per inbound record and recorded with their reason. A question left without an answer or
/// a reply records why (<see cref="IntegrationInboundUnanswered"/>): the installation not eligible, no <c>chat:write</c>, an empty question,
/// or a start refused because the installation stopped being eligible, which also releases the thread. A rejected bot token requires
/// reauthorization. Block actions and slash commands start no work.
/// </summary>
public sealed class SlackInbound(OperationInvoker destination, SlackLifecycle lifecycle, SlackLinkPrompts prompts, SlackWebApi slack,
    IIntegrationAgentRuns runs, SnapshotStore<Guid, IntegrationCredential> credentials,
    ILogger<SlackInbound> logger)
{
    public const string DirectMessagesOnlyText = "I answer only in direct messages.";
    public const string OtherChannelText =
        "I don't answer in this channel. Send me a direct message, or ask a Corfedo administrator to add this channel.";
    public const string PermissionsMissingText =
        "I can't answer yet: this Slack app needs new permissions. Ask a Corfedo administrator to install it again.";
    public const string FailedText = "Something went wrong and I couldn't answer. Try asking again.";

    public const int MaximumTextLength = 32_000, MaximumTitleLength = 200;

    public static readonly IReadOnlyList<SlackSuggestedPrompt> SuggestedPrompts =
    [
        new() { Title = "What can you do?", Message = "What can you help me with in our code?" },
        new() { Title = "Find an implementation", Message = "Where is user authentication implemented?" },
        new() { Title = "Explain the code", Message = "Give me an overview of the main repositories you can read." }
    ];

    public async Task<bool> ProcessAsync(RecordedInboundRequest message, Lease<Guid> lease, CancellationToken cancellationToken)
    {
        if (message.Kind != IntegrationInboundKind.Event || JsonNode.Parse(message.Payload) is not JsonObject callback
            || callback["event"] is not JsonObject @event || Text(callback, "team_id") is not { } team)
            return false;
        if (await lifecycle.HandleAsync(message.AppId, team, @event, cancellationToken)) return false;

        var type = Text(@event, "type");
        var question = SlackRequests.Question(callback);
        if ((question is null && type is not ("agent_session_stopped" or "app_home_opened"))
            || Text(@event, "user") is not { Length: > 0 and <= 64 } user
            || Text(@event, "channel") is not { Length: > 0 and <= 64 } channel)
            return false;

        // The installation of the app and team, when it is eligible.
        var installation = await destination.InvokeSystemAsync(new ResolveInstallation { AppId = message.AppId, ExternalWorkspaceId = team },
            cancellationToken: cancellationToken);
        if (installation is null || installation.BotUserId == user || (message.TenantId is { } tenant && tenant != installation.TenantId))
        {
            logger.LogInformation("Slack request {InboundId} of team {Team} has no installation of app {AppId}; it starts no work.",
                message.InboundId, team, message.AppId);
            return false;
        }
        if (await credentials.EligibleAsync(installation.TenantId, installation.InstallationId, cancellationToken) is not { } credential)
        {
            logger.LogInformation("Slack request {InboundId} of installation {InstallationId} is not eligible; it starts no work.",
                message.InboundId, installation.InstallationId);
            if (question is not null)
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

        var thread = Text(@event, "thread_ts");
        switch (type)
        {
            case "agent_session_stopped" when thread is { Length: <= 64 }:
                await StopAsync(installation, channel, thread, user, cancellationToken);
                return false;
            case "app_home_opened" when Text(@event, "tab") == "messages":
                await SuggestAsync(installation, credential, channel, cancellationToken);
                return false;
            case "message" or "app_mention" when Text(@event, "ts") is { Length: > 0 and <= 64 } ts:
                return await RequestAsync(message, lease, callback, @event, installation, credential, team, user, channel, thread, ts,
                    cancellationToken);
        }
        return false;
    }

    private async Task<bool> RequestAsync(RecordedInboundRequest message, Lease<Guid> lease, JsonObject callback, JsonObject @event,
        IntegrationInstallation installation, IntegrationCredential credential, string team, string user, string channel, string? thread, string ts,
        CancellationToken cancellationToken)
    {
        if (!credential.Grants(SlackManifest.ReplyScopes))
        {
            logger.LogWarning("Slack request {InboundId} of installation {InstallationId} gets no reply: the installation was not granted chat:write.",
                message.InboundId, installation.InstallationId);
            await destination.InvokeSystemAsync(
                new RecordUnanswered { InboundId = message.InboundId, Reason = IntegrationUnansweredReason.CannotPost }, cancellationToken);
            return false;
        }

        // Direct message channel IDs start with D; a mention anywhere else is a request in a channel.
        if (!channel.StartsWith('D') && !(installation.ChannelMode == Data.Entities.Integrations.IntegrationChannelMode.All
                || (installation.ChannelMode == Data.Entities.Integrations.IntegrationChannelMode.Selected
                    && installation.Channels.Any(x => x.Id == channel))))
        {
            // With selected channels the reply names no other channel, since they may be private.
            var selected = installation.ChannelMode == Data.Entities.Integrations.IntegrationChannelMode.Selected;
            await ReplyOnceAsync(message.InboundId, installation, channel, user, thread,
                selected ? IntegrationReplyReason.ChannelNotSelected : IntegrationReplyReason.DirectMessagesOnly,
                selected ? OtherChannelText : DirectMessagesOnlyText, cancellationToken,
                new()
                {
                    Text = SlackLinkPrompts.DirectMessageButton,
                    Url = await destination.InvokeSystemAsync(new DirectMessageAddress { Installation = installation }, cancellationToken)
                });
            return false;
        }

        // The requester: an unlinked user gets a link prompt.
        var actor = await destination.InvokeSystemAsync(new FindRequester
        {
            TenantId = installation.TenantId,
            InstallationId = installation.InstallationId,
            ExternalUserId = user
        }, cancellationToken);
        if (!credential.Grants(actor is null ? SlackManifest.LinkPromptScopes : SlackManifest.AnswerScopes))
        {
            await ReplyOnceAsync(message.InboundId, installation, channel, user, thread, IntegrationReplyReason.PermissionsMissing,
                PermissionsMissingText, cancellationToken);
            return false;
        }
        if (actor is null)
        {
            await prompts.PromptAsync(message.InboundId, installation, user, channel, thread, cancellationToken);
            return false;
        }

        var text = Request(Text(@event, "text") ?? "", installation.BotUserId);
        if (text.Length == 0)
        {
            await destination.InvokeSystemAsync(
                new RecordUnanswered { InboundId = message.InboundId, Reason = IntegrationUnansweredReason.EmptyQuestion }, cancellationToken);
            return false;
        }
        if (credential.ProfileId is not { } profile)
        {
            await ReplyOnceAsync(message.InboundId, installation, channel, user, thread, IntegrationReplyReason.NoProfile,
                "I can't answer yet: no AI profile is chosen for this Slack app. Ask a Corfedo administrator to choose one.", cancellationToken);
            return false;
        }

        // A request outside a thread starts one under its message; later replies in that thread continue its conversation.
        var session = new IntegrationSessionKey
        {
            TenantId = installation.TenantId,
            InstallationId = installation.InstallationId,
            ChannelId = channel,
            ThreadId = thread ?? ts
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
            ThreadId = session.ThreadId,
            ActorId = actor.Value
        };
        var integration = Actor(installation.TenantId, installation.InstallationId, actor.Value);
        StartAgentRunResponse started;
        try
        {
            started = await runs.StartAsync(integration, new StartAgentRunRequest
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
                "The installation of Slack request {InboundId} stopped being eligible before its run started; it starts no work.",
                message.InboundId);
            await destination.InvokeSystemAsync(new LeaveIntegrationSession { Session = session, Lease = lease }, cancellationToken);
            await destination.InvokeSystemAsync(
                new RecordUnanswered { InboundId = message.InboundId, Reason = IntegrationUnansweredReason.InstallationInactive }, cancellationToken);
            return false;
        }

        // The session admits a thread's next request only after its run ended; a run still in progress, or an inbound ID that started another
        // request, fails the request as a failure that is not transient.
        if (started.Outcome == StartAgentRunOutcome.ConversationBusy)
            throw new OperationFailure(FailureCode.Conflict, "A run of this conversation is in progress.");
        if (started.Outcome == StartAgentRunOutcome.ClientMessageConflict)
            throw new OperationFailure(FailureCode.Conflict, "The inbound message started another request.");
        if (started is not { Outcome: StartAgentRunOutcome.Started, RunId: { } run, ConversationId: { } conversation })
        {
            if (started.Outcome == StartAgentRunOutcome.ProfileUnavailable)
                await ReplyOnceAsync(message.InboundId, installation, channel, user, thread, IntegrationReplyReason.ProfileUnavailable,
                    "I can't answer with this Slack app's AI profile: it was removed, or you don't have access to it. Ask a Corfedo administrator.",
                    cancellationToken);
            else if (started.Limit is { } limit)
                await ReplyOnceAsync(message.InboundId, installation, channel, user, thread, IntegrationReplyReason.SpendingLimit,
                    (limit.Scope == AiLimitScope.Tenant
                        ? "Your workspace has reached its monthly AI spending limit."
                        : "You have reached your monthly AI spending limit.")
                    + $" It resets on {limit.ResetsAt.UtcDateTime.ToString("MMMM d", CultureInfo.InvariantCulture)}.", cancellationToken);
            await destination.InvokeSystemAsync(new LeaveIntegrationSession { Session = session, Lease = lease }, cancellationToken);
            return false;
        }

        // The relay delivers the run's answer to the thread.
        await destination.InvokeSystemAsync(new OpenSlackDelivery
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
            ThreadId = session.ThreadId,
            RecipientUserId = user,
            RecipientTeamId = Text(@event, "user_team") ?? team,
            Title = Title(text)
        }, cancellationToken);
        return false;
    }

    // The requester of the thread's current run stops it; a stop by anyone else, or with no run in progress, changes nothing.
    private async Task StopAsync(IntegrationInstallation installation, string channel, string thread, string user, CancellationToken cancellationToken)
    {
        var current = await destination.InvokeSystemAsync(new ListOpenSlackThreadDeliveries
        {
            TenantId = installation.TenantId,
            InstallationId = installation.InstallationId,
            ChannelId = channel,
            ThreadId = thread
        }, cancellationToken);
        foreach (var run in current.Where(x => x.RecipientUserId == user))
            await runs.CancelAsync(Actor(installation.TenantId, installation.InstallationId, run.ActorId), run.RunId, cancellationToken);
    }

    private async Task SuggestAsync(IntegrationInstallation installation, IntegrationCredential credential, string channel,
        CancellationToken cancellationToken)
    {
        if (!credential.Grants(SlackManifest.SuggestedPromptScopes) || await TokenAsync(installation, cancellationToken) is not { } token) return;
        if (await RejectedAsync(() => slack.SetSuggestedPromptsAsync(token, channel, "Try asking", SuggestedPrompts, cancellationToken)))
        {
            await destination.InvokeSystemAsync(
                new RequireSlackReauthorization { TenantId = installation.TenantId, InstallationId = installation.InstallationId },
                cancellationToken);
        }
    }

    /// <summary>
    /// Tells the requester of a question whose processing gave up that it could not be answered, at most once per request
    /// (<see cref="SendSteps"/>) and as far as Slack accepts it. A request that is not a question tells nobody.
    /// </summary>
    public async Task FailedAsync(RecordedInboundRequest message, CancellationToken cancellationToken)
    {
        if (message.Kind != IntegrationInboundKind.Event || JsonNode.Parse(message.Payload) is not JsonObject callback
            || SlackRequests.Question(callback) is null
            || callback["event"] is not JsonObject @event
            || Text(callback, "team_id") is not { } team
            || Text(@event, "user") is not { Length: > 0 and <= 64 } user
            || Text(@event, "channel") is not { Length: > 0 and <= 64 } channel)
            return;
        if (await destination.InvokeSystemAsync(new ResolveInstallation { AppId = message.AppId, ExternalWorkspaceId = team },
                cancellationToken: cancellationToken) is not { } installation
            || installation.BotUserId == user
            || await credentials.EligibleAsync(installation.TenantId, installation.InstallationId, cancellationToken)
                is not { BotToken: { } token } credential
            || !credential.Grants(SlackManifest.ReplyScopes))
            return;

        try
        {
            await SlackSends.AtMostOnceAsync(destination, logger, installation.TenantId, message.InboundId, SendSteps.Failed,
                send => slack.PostEphemeralAsync(token, channel, user, FailedText, Text(@event, "thread_ts"), send));
        }
        catch (SlackCallFailure failure)
        {
            logger.LogInformation("Slack did not post that request {InboundId} could not be answered ({ErrorCode}).", message.InboundId,
                failure.ErrorCode);
        }
    }

    // The reply is sent at least once (SendSteps): it is recorded right after the post, so a failed post is retried with the message and a
    // redelivered message posts nothing; a post whose record was lost, or two attempts on one message at once, may post it twice. An
    // installation no longer eligible posts nothing, and the question records why.
    private async Task ReplyOnceAsync(Guid inboundId, IntegrationInstallation installation, string channel, string user, string? thread,
        IntegrationReplyReason reason, string text, CancellationToken cancellationToken, SlackButton? button = null)
    {
        if (await destination.InvokeSystemAsync(new ReplyRecorded { TenantId = installation.TenantId, InboundId = inboundId }, cancellationToken))
            return;
        if (await TokenAsync(installation, cancellationToken) is not { } token)
        {
            await destination.InvokeSystemAsync(new RecordIneligible
            {
                TenantId = installation.TenantId,
                InboundId = inboundId,
                InstallationId = installation.InstallationId
            }, cancellationToken);
            return;
        }
        if (await RejectedAsync(() => slack.PostEphemeralAsync(token, channel, user, text, thread, SendSteps.Uncancelled, button)))
        {
            await destination.InvokeSystemAsync(
                new RequireSlackReauthorization { TenantId = installation.TenantId, InstallationId = installation.InstallationId },
                cancellationToken);
            return;
        }
        await destination.InvokeSystemAsync(new RecordReply { TenantId = installation.TenantId, InboundId = inboundId, Reason = reason },
            SendSteps.Uncancelled);
    }

    // Whether Slack rejected the bot token, which then requires reauthorization once the caller's transaction ended.
    private static async Task<bool> RejectedAsync(Func<Task> call)
    {
        try
        {
            await call();
            return false;
        }
        catch (SlackCallFailure failure) when (failure.TokenRejected)
        {
            return true;
        }
    }

    internal static IntegrationActor Actor(Guid tenantId, Guid installationId, Guid actor) => new()
    {
        TenantId = tenantId,
        InstallationId = installationId,
        ActorId = actor,
        ClientName = IntegrationProviders.Slack
    };

    // The bot token while the installation is eligible; null once it is not, so the call is skipped.
    private async Task<string?> TokenAsync(IntegrationInstallation installation, CancellationToken cancellationToken) =>
        (await credentials.EligibleAsync(installation.TenantId, installation.InstallationId, cancellationToken))?.BotToken;

    // A mention of the bot is not part of the question.
    private static string Request(string text, string botUserId)
    {
        var question = text.Replace($"<@{botUserId}>", "", StringComparison.Ordinal).Trim();
        return question.Length <= MaximumTextLength ? question : question[..MaximumTextLength];
    }

    // The session title: the question's first line, as a conversation's title.
    internal static string Title(string text)
    {
        var line = new string(text.Trim().Split('\n', 2)[0].Trim().Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        return line.Length <= MaximumTitleLength ? line : line[..(MaximumTitleLength - 1)] + "…";
    }

    private static string? Text(JsonObject json, string name) =>
        json[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
