using System.Net;
using Corfedo.Channel.Integrations.Inbound;
using Corfedo.Channel.Integrations.Sends;
using Corfedo.Channel.Integrations.Teams.Credentials;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Runtime.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Teams.Apps;
using Microsoft.Teams.Apps.Schema;
using IntegrationReplyReason = Corfedo.Data.Entities.Integrations.IntegrationReplyReason;

namespace Corfedo.Channel.Integrations.Teams.Inbound;

/// <summary>
/// Where a private reply went: its conversation, which a reply in a personal chat thread names by the chat's ID, the sent activity's ID when
/// Teams returned one, and whether it is a targeted message.
/// </summary>
public sealed record TeamsPrivatePost
{
    public required string ConversationId { get; init; }
    public string? ActivityId { get; init; }
    public required bool Targeted { get; init; }
}

/// <summary>
/// Replies only the requester sees. In a personal chat or Copilot conversation the reply is sent in place: at the top level, and for a
/// message written in a personal chat thread in that thread. In a group chat or channel it is a
/// targeted message in place, which Teams shows only to its recipient; a targeted message Teams refuses goes to the requester's 1:1 chat with
/// the agent, created when needed, and the conversation is owed a short public pointer to it. A user who removed the app has blocked the agent:
/// the pointer then says the reply needs the app. A refusal that says the agent is no longer in the conversation records it removed
/// (<see cref="TeamsLifecycle"/>), and nothing is sent. A throttled or unauthorized reply fails, so its request is retried.
/// <para>
/// A reply is sent at least once and its pointer at most once (<see cref="SendSteps"/>). The pointer follows the reply's record, so a
/// pointer Teams does not take never sends the reply again: it is sent again in place while Teams throttles it, and otherwise not at all.
/// </para>
/// </summary>
public sealed class TeamsReplies(OperationInvoker destination, TeamsConnector teams, TeamsAppTokens tokens, TeamsLifecycle lifecycle, TimeProvider time,
    ILogger<TeamsReplies> logger)
{
    public const string PointerText = "{0}, I sent you my reply in a 1:1 chat with me.";
    public const string BlockedText = "{0}, I can't reply to you privately. Add me in Teams to get my replies.";

    /// <summary>
    /// Sends the reply once per inbound record and records it with its reason. The reply is recorded right after it is sent, so a failed send is
    /// retried with the record and a redelivered record sends nothing; a send whose record was lost is sent again. A reply that could not be
    /// sent records why the question was not answered.
    /// </summary>
    public async Task ReplyOnceAsync(Guid inboundId, IntegrationInstallation installation, TeamsActivity activity, IntegrationReplyReason reason, string text,
        CancellationToken cancellationToken)
    {
        if (await destination.InvokeSystemAsync(new ReplyRecorded { TenantId = installation.TenantId, InboundId = inboundId }, cancellationToken)) return;
        var (post, pointer) = await SendPrivateAsync(installation, activity, text, cancellationToken);
        if (post is null)
            await destination.InvokeSystemAsync(new RecordUnanswered { InboundId = inboundId, Reason = IntegrationUnansweredReason.CannotPost }, cancellationToken);
        else
            await destination.InvokeSystemAsync(new RecordReply { TenantId = installation.TenantId, InboundId = inboundId, Reason = reason }, SendSteps.Uncancelled);
        await PointAsync(inboundId, SendSteps.ReplyPointer, installation, activity, pointer, cancellationToken);
    }

    /// <summary>
    /// Sends text only the requester sees. Returns where it went, null when nothing reached them, and the public pointer the conversation
    /// is owed, null when none is: the caller records the reply and then sends the pointer (<see cref="PointAsync"/>). The calls that
    /// create a message are not cancelled (<see cref="SendSteps.Uncancelled"/>).
    /// </summary>
    public async Task<(TeamsPrivatePost? Post, string? Pointer)> SendPrivateAsync(IntegrationInstallation installation, TeamsActivity activity, string text,
        CancellationToken cancellationToken)
    {
        if (await tokens.ForAsync(installation.AppId, cancellationToken) is not { } access)
        {
            logger.LogWarning("Teams app {AppId} has no credential in this process; nothing is sent.", installation.AppId);
            return default;
        }
        try
        {
            if (activity.Private)
            {
                // A thread is named by its chat's ID, which also names the reply for a later edit.
                var (conversation, root) = activity is { ThreadReply: true, Thread: { } thread } ? (thread.ChatId, thread.RootId) : (activity.ConversationId, null);
                return (new()
                {
                    ConversationId = conversation, Targeted = false,
                    ActivityId = await SendAsync(installation, access, activity, conversation, Message(text), false, SendSteps.Uncancelled, root)
                }, null);
            }
            var targeted = Message(text).WithRecipient(new TeamsChannelAccount { Id = activity.FromId, Name = activity.FromName }, isTargeted: true);
            try
            {
                return (new()
                {
                    ConversationId = activity.ConversationId, Targeted = true,
                    ActivityId = await SendAsync(installation, access, activity, activity.ConversationId, targeted, true, SendSteps.Uncancelled)
                }, null);
            }
            catch (TeamsRefusal refusal) when (Declined(refusal))
            {
                logger.LogInformation("Teams refused a targeted reply in a {Kind} ({Code}); it goes to the requester's 1:1 chat.", activity.Kind, refusal.Code);
            }
            string chat;
            string? id;
            try
            {
                chat = await teams.PersonalChatAsync(access.Token, activity.ServiceUrl, access.ApplicationId, activity.FromId, activity.TenantId, cancellationToken);
                id = await SendAsync(installation, access, activity, chat, Message(text), false, SendSteps.Uncancelled);
            }
            catch (TeamsRefusal refusal) when (refusal.Blocked)
            {
                return (null, BlockedText);
            }
            return (new() { ConversationId = chat, ActivityId = id, Targeted = false }, PointerText);
        }
        catch (TeamsRefusal refusal) when (refusal.Removed)
        {
            await lifecycle.RemovedAsync(installation, activity, cancellationToken);
            return default;
        }
    }

    /// <summary>
    /// Sends the public pointer a private reply left owed (<paramref name="pointer"/>, null for none), at most once for the inbound record
    /// and <paramref name="step"/>. It never fails its caller for Teams' answer: a pointer Teams throttles is sent again in place, and one it
    /// does not take, or whose outcome is unknown, is logged and not sent (<see cref="SendSteps.PointAsync"/>).
    /// </summary>
    public async Task PointAsync(Guid inboundId, string step, IntegrationInstallation installation, TeamsActivity activity, string? pointer,
        CancellationToken cancellationToken)
    {
        if (pointer is null) return;
        TeamsAppAccess? access;
        try { access = await tokens.ForAsync(installation.AppId, cancellationToken); }
        catch (TeamsEntraFailure failure)
        {
            logger.LogInformation("Teams app {AppId} got no token for the pointer to a private reply ({Code}).", installation.AppId, failure.Code);
            return;
        }
        if (access is null) return;
        var text = string.Format(System.Globalization.CultureInfo.InvariantCulture, pointer, activity.FromName.Length > 0 ? activity.FromName : "Hi");
        await TeamsSends.PointAsync(destination, logger, time, installation.TenantId, inboundId, step,
            send => SendAsync(installation, access, activity, activity.ConversationId, Message(text), false, send), cancellationToken);
    }

    /// <summary>A plain Markdown message.</summary>
    public static MessageActivityInput Message(string text) => new MessageActivityInput().WithText(text, TextFormats.Markdown);

    private async Task<string?> SendAsync(IntegrationInstallation installation, TeamsAppAccess access, TeamsActivity activity, string conversationId,
        MessageActivityInput message, bool targeted, CancellationToken cancellationToken, string? threadRootId = null)
    {
        try { return await teams.SendAsync(access.Token, activity.ServiceUrl, conversationId, message, targeted, cancellationToken, threadRootId); }
        catch (TeamsRefusal refusal) when (refusal.Unauthorized)
        {
            tokens.Refused(installation.AppId);
            throw;
        }
    }

    // A targeted message Teams does not accept falls back to the 1:1 chat; throttling, a refused token and a removal do not.
    private static bool Declined(TeamsRefusal refusal) =>
        (int)refusal.Status is >= 400 and < 500 && refusal.Status != HttpStatusCode.TooManyRequests && !refusal.Unauthorized && !refusal.Removed;
}
