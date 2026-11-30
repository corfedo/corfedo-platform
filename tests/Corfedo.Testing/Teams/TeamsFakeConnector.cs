using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace Corfedo.Testing.Teams;

public sealed partial class TeamsFake
{
    /// <summary>Teams closes a stream this long after its opening request.</summary>
    public static readonly TimeSpan StreamLifetime = TimeSpan.FromMinutes(10);
    /// <summary>Targeted messages expire this long after they are sent.</summary>
    public static readonly TimeSpan TargetedLifetime = TimeSpan.FromHours(24);
    private const string StreamNotAllowed = "ContentStreamNotAllowed", BadArgument = "BadArgument";
    private const string ThreadSeparator = ";messageid=";

    private readonly Dictionary<string, TeamsFakeConversation> _conversations = [];
    // Personal chats by their chat ID.
    private readonly Dictionary<string, TeamsFakeConversation> _chats = [];
    private readonly Dictionary<string, TeamsTeam> _teams = [];
    private readonly Dictionary<string, TeamsUser> _users = [];
    private readonly List<TeamsSentActivity> _activities = [];
    private readonly Dictionary<string, TeamsStream> _streams = [];
    private readonly HashSet<(string UserId, string AppId)> _blocked = [];
    private readonly HashSet<(string TenantId, string AppId)> _disabled = [];
    private readonly Dictionary<string, List<DateTimeOffset>> _conversationRequests = [];
    private readonly Dictionary<string, DateTimeOffset> _streamRequests = [];
    private (int Requests, TimeSpan Window, TimeSpan RetryAfter)? _conversationLimit;
    private TimeSpan? _streamInterval;
    private long _nextActivityId;

    /// <summary>
    /// The size limit of a message: its text, attachments and entities counted as UTF-16 bytes. Microsoft documents about 100 KB;
    /// above it a message gets 413 <c>MessageSizeTooBig</c> and a stream 403 <c>Message size too large</c>.
    /// </summary>
    public int MaximumMessageBytes { get; set; } = 100 * 1024;

    public TeamsUser AddUser(string tenantId, string name, bool isAdmin = false)
    {
        var user = new TeamsUser
        {
            Id = "29:1" + RandomId(86), AadObjectId = Guid.NewGuid().ToString(), TenantId = tenantId, Name = name, IsAdmin = isAdmin,
            UserPrincipalName = name.ToLowerInvariant().Replace(' ', '.') + "@example.onmicrosoft.com"
        };
        lock (_gate) _users[user.Id] = user;
        return user;
    }

    /// <summary>The user's personal chat with the bot, created when it does not exist; Teams' IDs of these chats are 131 characters.</summary>
    public TeamsFakeConversation AddPersonalChat(TeamsBot bot, TeamsUser user)
    {
        lock (_gate)
        {
            var chat = PersonalChat(bot, user) ?? NewPersonalChat(bot, user);
            chat.Bots.Add(bot.AppId);
            return chat;
        }
    }

    private TeamsFakeConversation NewPersonalChat(TeamsBot bot, TeamsUser user)
    {
        var chat = new TeamsFakeConversation
        {
            Id = "a:1" + RandomId(128), ChatId = $"19:{user.AadObjectId}_{bot.AppId}@unq.gbl.spaces", Type = TeamsConversationType.Personal, TenantId = user.TenantId
        };
        chat.Members.Add(user.Id);
        _conversations[chat.Id] = chat;
        _chats[chat.ChatId] = chat;
        return chat;
    }

    /// <summary>Records a top-level message a person wrote in a personal chat, which a thread can hang from (<see cref="TeamsActivities"/>).</summary>
    public void UserMessage(TeamsFakeConversation chat, string messageId) { lock (_gate) chat.UserMessages[messageId] = false; }
    /// <summary>
    /// Teams no longer has the message: a thread under it gets 404 <c>ActivityNotFoundInConversation</c>. A message the person deletes stays
    /// a root (live: the deleted question keeps its thread and the thread takes new messages).
    /// </summary>
    public void RemoveUserMessage(TeamsFakeConversation chat, string messageId) { lock (_gate) chat.UserMessages[messageId] = true; }

    /// <summary>A group chat with the bot in it; <paramref name="copilot"/> makes it a Microsoft 365 Copilot conversation.</summary>
    public TeamsFakeConversation AddGroupChat(TeamsBot bot, IEnumerable<TeamsUser> members, string? name = null, bool copilot = false)
    {
        var list = members.ToList();
        var chat = new TeamsFakeConversation
        {
            Id = $"19:{Guid.NewGuid():N}@thread.v2", Type = TeamsConversationType.GroupChat, TenantId = list[0].TenantId, Name = name, Copilot = copilot
        };
        foreach (var member in list) chat.Members.Add(member.Id);
        chat.Bots.Add(bot.AppId);
        lock (_gate) _conversations[chat.Id] = chat;
        return chat;
    }

    /// <summary>A team with the bot installed: its General channel, whose ID is the team's, and the named standard channels.</summary>
    public TeamsTeam AddTeam(TeamsBot bot, IEnumerable<TeamsUser> members, string name, params string[] channels)
    {
        var list = members.ToList();
        var team = new TeamsTeam { Id = $"19:{RandomId(44)}@thread.tacv2", Name = name, AadGroupId = Guid.NewGuid().ToString(), TenantId = list[0].TenantId };
        foreach (var channelName in channels.Prepend(null))
        {
            var channel = new TeamsFakeConversation
            {
                Id = channelName is null ? team.Id : $"19:{Guid.NewGuid():N}@thread.tacv2", Type = TeamsConversationType.Channel,
                TenantId = team.TenantId, Name = channelName, Team = team
            };
            foreach (var member in list) channel.Members.Add(member.Id);
            channel.Bots.Add(bot.AppId);
            team.ChannelList.Add(channel);
        }
        lock (_gate)
        {
            _teams[team.Id] = team;
            foreach (var channel in team.ChannelList) _conversations[channel.Id] = channel;
        }
        return team;
    }

    /// <summary>The conversation ID of a channel thread, as activities in it carry it.</summary>
    public static string ChannelThread(TeamsFakeConversation channel, string rootMessageId) => channel.Id + ThreadSeparator + rootMessageId;

    /// <summary>Removes the bot from a conversation or, for a channel, from its team; sends to it then get <c>BotNotInConversationRoster</c>.</summary>
    public void RemoveBot(TeamsBot bot, TeamsFakeConversation conversation)
    {
        lock (_gate)
            foreach (var target in conversation.Team?.ChannelList ?? [conversation]) target.Bots.Remove(bot.AppId);
    }

    /// <summary>The user blocks the bot: sends to their personal chat get <c>ConversationBlockedByUser</c>.</summary>
    public void BlockBot(TeamsUser user, TeamsBot bot) { lock (_gate) _blocked.Add((user.Id, bot.AppId)); }
    /// <summary>A tenant administrator disables the bot: every call in the tenant gets <c>BotDisabledByAdmin</c>.</summary>
    public void DisableBot(string tenantId, TeamsBot bot) { lock (_gate) _disabled.Add((tenantId, bot.AppId)); }
    public void EnableBot(string tenantId, TeamsBot bot) { lock (_gate) _disabled.Remove((tenantId, bot.AppId)); }

    /// <summary>A user presses the stop control under an open stream; Teams sends the bot nothing.</summary>
    public void StopStreamByUser(string streamId)
    {
        lock (_gate) _streams[streamId] = _streams[streamId] with { State = TeamsStreamState.StoppedByUser };
        Changed();
    }

    /// <summary>Answers 429 when a conversation receives more than <paramref name="requests"/> sends, updates, deletes and creations in <paramref name="window"/>.</summary>
    public void LimitConversations(int requests, TimeSpan window, TimeSpan retryAfter) { lock (_gate) _conversationLimit = (requests, window, retryAfter); }
    /// <summary>Answers 429 to a stream request that follows the stream's previous one within <paramref name="interval"/>.</summary>
    public void LimitStreams(TimeSpan interval) { lock (_gate) _streamInterval = interval; }

    public TeamsFakeConversation? Conversation(string id) { lock (_gate) return Resolve(id); }
    public TeamsStream Stream(string id) { lock (_gate) return _streams[id]; }
    public IReadOnlyList<TeamsStream> Streams { get { lock (_gate) return [.. _streams.Values]; } }
    public TeamsSentActivity? Activity(string id) { lock (_gate) return _activities.LastOrDefault(activity => activity.Id == id); }
    /// <summary>Activities sent to a conversation or channel thread, in order, as they now are; for a personal chat at its top level.</summary>
    public IReadOnlyList<TeamsSentActivity> Activities(string conversationId)
    {
        lock (_gate)
        {
            var personal = _conversations.GetValueOrDefault(conversationId) is { Type: TeamsConversationType.Personal } chat ? chat : null;
            return [.. _activities.Where(activity => activity.ThreadRootId is null
                && (activity.ConversationId == conversationId || personal is not null && Resolve(activity.ConversationId) == personal))];
        }
    }

    /// <summary>Activities posted in the thread under a top-level message of a personal chat, in order, as they now are.</summary>
    public IReadOnlyList<TeamsSentActivity> ThreadActivities(TeamsFakeConversation chat, string rootId)
    {
        lock (_gate) return [.. _activities.Where(activity => activity.ThreadRootId == rootId && Resolve(activity.ConversationId) == chat)];
    }

    private (string Operation, Func<HttpContext, TeamsApiCall, string[], IResult>? Handle) ConnectorRoute(string method, string[] s) => (method, s[2..]) switch
    {
        ("POST", ["v3", "conversations"]) => (TeamsOperations.CreateConversation, (_, call, _) => Connector(call, bot => CreateConversation(bot, call))),
        ("POST", ["v3", "conversations", var id, "activities"]) => (TeamsOperations.SendActivity, (context, call, _) => Connector(call, bot => Send(bot, call, id, null, Targeted(context)))),
        ("POST", ["v3", "conversations", var id, "activities", var replyTo]) => (TeamsOperations.ReplyToActivity, (context, call, _) => Connector(call, bot => Send(bot, call, id, replyTo, Targeted(context)))),
        ("POST", ["v3", "conversations", var id, "replyChains", var root]) => (TeamsOperations.SendReplyChainActivity, (context, call, _) => Connector(call, bot => SendToThread(bot, call, id, root, Targeted(context)))),
        ("PUT", ["v3", "conversations", var id, "activities", var activityId]) => (TeamsOperations.UpdateActivity, (context, call, _) => Connector(call, bot => Update(bot, call, id, activityId, Targeted(context)))),
        ("DELETE", ["v3", "conversations", var id, "activities", var activityId]) => (TeamsOperations.DeleteActivity, (context, call, _) => Connector(call, bot => Delete(bot, id, activityId, Targeted(context)))),
        ("GET", ["v3", "teams", var id]) => (TeamsOperations.GetTeam, (_, call, _) => Connector(call, bot => Team(bot, id, channels: false))),
        ("GET", ["v3", "teams", var id, "conversations"]) => (TeamsOperations.GetTeamChannels, (_, call, _) => Connector(call, bot => Team(bot, id, channels: true))),
        _ => ("unknown", null)
    };

    private static bool Targeted(HttpContext context) => context.Request.Query["isTargetedActivity"] == "true";

    private IResult Connector(TeamsApiCall call, Func<TeamsBot, IResult> handle) =>
        AuthenticateBot(call, out var refused) is { } bot ? handle(bot) : refused!;

    /// <summary>The refusals every call to a conversation can get, in the order Teams' documentation lists them, then the rate limit.</summary>
    private IResult? Admit(TeamsBot bot, string conversationId, out TeamsFakeConversation conversation)
    {
        conversation = Resolve(conversationId)!;
        // Live, a personal chat's thread named by the conversation ID in place of the chat ID.
        if (conversation is null && PersonalThreadOfConversationId(conversationId))
            return ConnectorError(403, BadArgument, "Failed to decrypt conversation id");
        if (conversation is null) return ConnectorError(404, "ConversationNotFound", "Conversation not found.");
        if (_disabled.Contains((conversation.TenantId, bot.AppId))) return ConnectorError(403, "BotDisabledByAdmin", "The tenant admin disabled this bot");
        if (!conversation.Bots.Contains(bot.AppId)) return ConnectorError(403, "BotNotInConversationRoster", "The bot is not part of the conversation roster.");
        if (conversation.Type == TeamsConversationType.Personal && conversation.Members.Any(member => _blocked.Contains((member, bot.AppId))))
            return ConnectorError(403, "ConversationBlockedByUser", "User blocked the conversation with the bot.");
        if (_conversationLimit is var (requests, window, retryAfter))
        {
            var now = _time.GetUtcNow();
            if (!_conversationRequests.TryGetValue(conversation.Id, out var times)) _conversationRequests[conversation.Id] = times = [];
            times.RemoveAll(time => time <= now - window);
            if (times.Count >= requests) return Throttled(retryAfter);
            times.Add(now);
        }
        return null;
    }

    // A conversation by its ID or a personal chat's chat ID; a thread separator names a channel's thread or, after a chat ID, a personal chat's.
    private TeamsFakeConversation? Resolve(string id)
    {
        var index = id.IndexOf(ThreadSeparator, StringComparison.Ordinal);
        var name = index < 0 ? id : id[..index];
        if (_chats.TryGetValue(name, out var chat)) return chat;
        var conversation = _conversations.GetValueOrDefault(name);
        return index < 0 || conversation?.Type == TeamsConversationType.Channel ? conversation : null;
    }

    private bool PersonalThreadOfConversationId(string id) =>
        id.IndexOf(ThreadSeparator, StringComparison.Ordinal) is > 0 and var index
        && _conversations.GetValueOrDefault(id[..index]) is { Type: TeamsConversationType.Personal };

    // A send to the thread under a top-level message (https://learn.microsoft.com/microsoftteams/platform/bots/how-to/conversations/agent-chat-threads):
    // in a channel the channel's thread, in a personal chat named by its chat ID or conversation ID the thread of a message the person or the
    // bot wrote at the top level.
    private IResult SendToThread(TeamsBot bot, TeamsApiCall call, string conversationId, string rootId, bool targeted)
    {
        lock (_gate)
        {
            var conversation = Resolve(conversationId);
            if (conversation?.Type == TeamsConversationType.Channel) return Send(bot, call, ChannelThread(conversation, rootId), null, targeted);
            if (conversation is { Type: TeamsConversationType.Personal } chat)
            {
                if (chat.ThreadsRefused) return ConnectorError(400, BadArgument, "Reply chains is not allowed in this thread type.");
                if (targeted) return ConnectorError(400, BadArgument, "Targeted messages are not supported for 1:1 bot thread.");
                var known = chat.UserMessages.TryGetValue(rootId, out var removed) ? !removed
                    : _activities.Any(x => x.Id == rootId && x.ThreadRootId is null && !x.Deleted && Resolve(x.ConversationId) == chat);
                if (!known) return ConnectorError(404, "ActivityNotFoundInConversation", "Conversation not found.");
                return Send(bot, call, conversationId, null, false, rootId);
            }
            if (conversation is not null) return ConnectorError(400, BadArgument, "Reply chains is not allowed in this thread type.");
            return Send(bot, call, conversationId, null, targeted);
        }
    }

    private TeamsFakeConversation? PersonalChat(TeamsBot bot, TeamsUser user) => _conversations.Values.FirstOrDefault(conversation =>
        conversation.Type == TeamsConversationType.Personal && conversation.Members.Contains(user.Id) && conversation.TenantId == user.TenantId);

    private IResult Send(TeamsBot bot, TeamsApiCall call, string conversationId, string? replyToId, bool targeted, string? threadRootId = null)
    {
        if (call.Json is not { } activity) return ConnectorError(400, BadArgument, "Invalid activity.");
        if (replyToId is not null) activity["replyToId"] = replyToId;
        lock (_gate)
        {
            if (Admit(bot, conversationId, out var conversation) is { } refused) return refused;
            // A personal chat's chat ID with a thread separator names the thread under that message.
            if (threadRootId is null && conversation.Type == TeamsConversationType.Personal
                && conversationId.IndexOf(ThreadSeparator, StringComparison.Ordinal) is var separator and >= 0)
                threadRootId = conversationId[(separator + ThreadSeparator.Length)..];
            var entities = activity["entities"] as JsonArray ?? [];
            if (entities.OfType<JsonObject>().Any(e => Text(e, "type") == "planInfo" && Text(e, "planType") == "complete" && e["steps"] is not null))
                return ConnectorError(400, BadArgument, "Invalid plan activity: steps are not allowed when planType is complete.");
            string? targetedTo = null;
            if (targeted)
            {
                targetedTo = Text(activity["recipient"], "id");
                if (targetedTo is null) return ConnectorError(400, BadArgument, "A targeted activity needs a recipient.");
                if (conversation.Type == TeamsConversationType.Personal) return ConnectorError(400, BadArgument, "Targeted activities are not supported in personal chats.");
                if (!conversation.Members.Contains(targetedTo)) return ConnectorError(400, BadArgument, "The recipient is not a member of the conversation.");
            }
            var streamInfo = entities.OfType<JsonObject>().FirstOrDefault(e => string.Equals(Text(e, "type"), "streaminfo", StringComparison.OrdinalIgnoreCase));
            if (streamInfo is not null) return Stream(bot, conversation, conversationId, activity, streamInfo);
            if (Text(activity, "type") != "message") return Results.Ok();
            if (Oversized(activity)) return ConnectorError(413, "MessageSizeTooBig", "Message size too large.");
            var id = NextActivityId();
            if (Unshown(conversation, activity)) return Json(new JsonObject { ["id"] = id }, 201);
            _activities.Add(new TeamsSentActivity
            {
                Id = id, ConversationId = conversationId, ThreadRootId = threadRootId, BotAppId = bot.AppId, Activity = activity, TargetedTo = targetedTo,
                SentAt = _time.GetUtcNow()
            });
            return Json(new JsonObject { ["id"] = id }, 201);
        }
    }

    private IResult Stream(TeamsBot bot, TeamsFakeConversation conversation, string conversationId, JsonObject activity, JsonObject info)
    {
        var type = Text(activity, "type"); var text = Text(activity, "text");
        var streamType = Text(info, "streamType"); var streamId = Text(info, "streamId");
        var sequence = info["streamSequence"] is JsonValue value && value.TryGetValue<int>(out var number) ? number : (int?)null;
        var now = _time.GetUtcNow();
        if (streamId is null)
        {
            if (type != "typing" || streamType is not ("informative" or "streaming")) return ConnectorError(400, "BadRequest", "A stream opens with a typing activity.");
            if (sequence != 1) return ConnectorError(400, "BadRequest", "Start streaming activities should have streamSequence 1.");
            if (string.IsNullOrEmpty(text)) return ConnectorError(400, "BadRequest", "Start streaming activities should include text");
            if (streamType == "informative" && text.Length > 1000) return ConnectorError(400, "BadRequest", "Informative updates are at most 1000 characters.");
            if (_streams.Values.Any(open => open.ConversationId == conversationId && open.BotAppId == bot.AppId
                && open.State == TeamsStreamState.Open && now - open.OpenedAt < StreamLifetime))
                return ConnectorError(403, StreamNotAllowed, "Content stream is not allowed");
            var id = NextActivityId();
            var content = streamType == "streaming";
            var shown = !Unshown(conversation, activity);
            _streams[id] = new TeamsStream
            {
                Id = id, ConversationId = conversationId, BotAppId = bot.AppId, OpenedAt = now, LastSequence = 1, Requests = 1,
                Text = content && shown ? text : "", Informative = content || !shown ? null : text, ContentStarted = content
            };
            _streamRequests[id] = now;
            return Json(new JsonObject { ["id"] = id }, 201);
        }
        if (!_streams.TryGetValue(streamId, out var stream) || stream.ConversationId != conversationId || stream.BotAppId != bot.AppId)
            return ConnectorError(400, "BadRequest", "Unknown stream.");
        if (stream.State == TeamsStreamState.StoppedByUser) return ConnectorError(403, StreamNotAllowed, "Content stream was cancelled by user.");
        if (stream.State == TeamsStreamState.Final) return ConnectorError(403, StreamNotAllowed, "Content stream is not allowed on an already completed streamed message");
        if (now - stream.OpenedAt >= StreamLifetime) return ConnectorError(403, StreamNotAllowed, "Content stream finished due to exceeded streaming time.");
        if (_streamInterval is { } interval && now - _streamRequests[streamId] < interval) return Throttled(interval - (now - _streamRequests[streamId]));
        _streamRequests[streamId] = now;
        stream = stream with { Requests = stream.Requests + 1 };
        if (streamType == "final")
        {
            if (type != "message" || sequence is not null) return ConnectorError(400, "BadRequest", "A final streaming activity is a message without streamSequence.");
            if (Oversized(activity)) return ConnectorError(403, StreamNotAllowed, "Message size too large");
            if (Unshown(conversation, activity))
            {
                _streams[streamId] = stream;
                return Results.StatusCode(202);
            }
            _streams[streamId] = stream with { State = TeamsStreamState.Final, Final = activity };
            _activities.Add(new TeamsSentActivity { Id = streamId, ConversationId = conversationId, BotAppId = bot.AppId, Activity = activity, SentAt = now });
            return Results.StatusCode(202);
        }
        if (type != "typing" || sequence is null || streamType is not ("informative" or "streaming"))
            return ConnectorError(400, "BadRequest", "A streaming update is a typing activity with streamSequence.");
        if (sequence <= stream.LastSequence)
        {
            _streams[streamId] = stream with { Dropped = stream.Dropped + 1 };
            return Json(new JsonObject { ["error"] = new JsonObject
            {
                ["code"] = "ContentStreamSequenceOrderPreConditionFailed", ["message"] = "PreCondition failed exception when processing streaming activity."
            } }, 202);
        }
        if (streamType == "informative")
        {
            _streams[streamId] = stream with
            {
                LastSequence = sequence.Value, Informative = stream.ContentStarted || Unshown(conversation, activity) ? stream.Informative : text
            };
            return Results.StatusCode(202);
        }
        if (text is null || !text.StartsWith(stream.Text, StringComparison.Ordinal))
        {
            _streams[streamId] = stream;
            return ConnectorError(403, StreamNotAllowed, "Request streamed content should contain the previously streamed content");
        }
        if (Oversized(activity)) return ConnectorError(403, StreamNotAllowed, "Message size too large");
        _streams[streamId] = stream with
        {
            LastSequence = sequence.Value, Text = Unshown(conversation, activity) ? stream.Text : text, ContentStarted = true
        };
        return Results.StatusCode(202);
    }

    private IResult Update(TeamsBot bot, TeamsApiCall call, string conversationId, string activityId, bool targeted)
    {
        if (call.Json is not { } activity) return ConnectorError(400, BadArgument, "Invalid activity.");
        lock (_gate)
        {
            if (Admit(bot, conversationId, out _) is { } refused) return refused;
            if (Existing(bot, conversationId, activityId, targeted) is not (var index, null)) return Existing(bot, conversationId, activityId, targeted).Refused!;
            var existing = _activities[index];
            if (existing.TargetedTo is not null && activity["recipient"] is not null)
                return ConnectorError(400, BadArgument, "A recipient is not allowed when a targeted activity is updated.");
            if (Oversized(activity)) return ConnectorError(413, "MessageSizeTooBig", "Message size too large.");
            _activities[index] = existing with { Activity = activity, Updates = existing.Updates + 1 };
            return Json(new JsonObject { ["id"] = activityId });
        }
    }

    private IResult Delete(TeamsBot bot, string conversationId, string activityId, bool targeted)
    {
        lock (_gate)
        {
            if (Admit(bot, conversationId, out _) is { } refused) return refused;
            var (index, failure) = Existing(bot, conversationId, activityId, targeted);
            if (failure is not null) return failure;
            _activities[index] = _activities[index] with { Deleted = true };
            return Results.Ok();
        }
    }

    private (int Index, IResult? Refused) Existing(TeamsBot bot, string conversationId, string activityId, bool targeted)
    {
        var index = _activities.FindLastIndex(activity => activity.Id == activityId && activity.BotAppId == bot.AppId
            && (activity.ConversationId == conversationId || activity.ConversationId.StartsWith(conversationId + ThreadSeparator, StringComparison.Ordinal)
                || Resolve(activity.ConversationId) is { Type: TeamsConversationType.Personal } chat && Resolve(conversationId) == chat));
        if (index < 0 || _activities[index].Deleted
            || _activities[index].TargetedTo is not null && _time.GetUtcNow() - _activities[index].SentAt >= TargetedLifetime)
            return (-1, ConnectorError(404, "ActivityNotFoundInConversation", "Conversation not found."));
        if (targeted != (_activities[index].TargetedTo is not null))
            return (-1, ConnectorError(400, BadArgument, "isTargetedActivity does not match the activity."));
        return (index, null);
    }

    private IResult CreateConversation(TeamsBot bot, TeamsApiCall call)
    {
        if (call.Json is not { } parameters) return ConnectorError(400, BadArgument, "Invalid conversation parameters.");
        var members = parameters["members"] as JsonArray;
        var tenantId = Text(parameters, "tenantId") ?? Text(parameters["channelData"]?["tenant"], "id");
        lock (_gate)
        {
            if (parameters["isGroup"]?.GetValue<bool>() == true || members is not { Count: 1 } || Text(members[0], "id") is not { } userId
                || !_users.TryGetValue(userId, out var user) || user.TenantId != tenantId)
                return ConnectorError(400, BadArgument, "Invalid conversation parameters.");
            if (_disabled.Contains((user.TenantId, bot.AppId))) return ConnectorError(403, "BotDisabledByAdmin", "The tenant admin disabled this bot");
            if (!_conversations.Values.Any(conversation => conversation.Bots.Contains(bot.AppId) && conversation.Members.Contains(user.Id)))
                return ConnectorError(403, "ForbiddenOperationException", "Bot is not installed in user's personal scope");
            var chat = PersonalChat(bot, user) ?? NewPersonalChat(bot, user);
            chat.Bots.Add(bot.AppId);
            return Json(new JsonObject { ["id"] = chat.Id }, 201);
        }
    }

    private IResult Team(TeamsBot bot, string teamId, bool channels)
    {
        lock (_gate)
        {
            if (!_teams.TryGetValue(teamId, out var team)) return ConnectorError(404, "ConversationNotFound", "Conversation not found.");
            if (Admit(bot, team.Id, out _) is { } refused) return refused;
            if (!channels)
                return Json(new JsonObject
                {
                    ["id"] = team.Id, ["name"] = team.Name, ["aadGroupId"] = team.AadGroupId, ["type"] = "standard",
                    ["channelCount"] = team.ChannelList.Count, ["memberCount"] = team.General.Members.Count
                });
            var list = new JsonArray();
            foreach (var channel in team.ChannelList)
            {
                var entry = new JsonObject { ["id"] = channel.Id };
                if (channel.Name is not null) entry["name"] = channel.Name;
                list.Add(entry);
            }
            return Json(new JsonObject { ["conversations"] = list });
        }
    }

    // Microsoft 365 Copilot answers an activity sent as extendedmarkdown as it answers any other but does not show it: a message, a stream's
    // final message, or a stream's informative update or streamed text. That an unshown final message leaves the stream open is an assumption
    // of the fake, not observed.
    private static bool Unshown(TeamsFakeConversation conversation, JsonObject activity) =>
        conversation.Copilot && Text(activity, "textFormat") == "extendedmarkdown";

    private bool Oversized(JsonObject activity)
    {
        var measured = (Text(activity, "text") ?? "") + activity["attachments"]?.ToJsonString() + activity["entities"]?.ToJsonString();
        return Encoding.Unicode.GetByteCount(measured) > MaximumMessageBytes;
    }

    private string NextActivityId() => (++_nextActivityId).ToString();

    private static string RandomId(int length)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        return string.Create(length, 0, (span, _) => { for (var i = 0; i < span.Length; i++) span[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)]; });
    }
}
