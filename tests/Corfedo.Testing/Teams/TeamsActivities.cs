using System.Text.Json.Nodes;

namespace Corfedo.Testing.Teams;

/// <summary>
/// Inbound activities in the shapes a live tenant sent: personal, group chat, channel and Microsoft 365 Copilot messages,
/// <c>installationUpdate</c>, <c>conversationUpdate</c> and the feedback invoke. Message IDs are 13-digit numbers; event
/// activities carry <c>f:</c> and a GUID.
/// </summary>
public sealed class TeamsActivities(TeamsFake fake, TeamsBot bot)
{
    private long _nextId = fake.Time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>
    /// A message in the user's personal chat with the bot, with the client's <c>clientInfo</c> entity: a top-level message when
    /// <paramref name="rootId"/> is null, a reply in the thread under that message otherwise. It names the chat in <c>channelData.chat.id</c>
    /// and the thread's root in <c>channelData.replyChain.id</c>, its own ID for a top-level message, and carries no <c>replyToId</c>.
    /// </summary>
    public JsonObject PersonalMessage(TeamsFakeConversation chat, TeamsUser from, string text, string? rootId = null)
    {
        var id = NextId();
        var activity = Message(chat, chat.Id, from, text, mention: false, entities: [ClientInfo()], channelData: new JsonObject
        {
            ["tenant"] = Tenant(chat.TenantId), ["chat"] = new JsonObject { ["id"] = chat.ChatId }, ["replyChain"] = new JsonObject { ["id"] = rootId ?? id }
        });
        activity["id"] = id;
        if (rootId is null) fake.UserMessage(chat, id);
        return activity;
    }

    /// <summary>A message mentioning the bot in a group chat; Teams delivers no group chat message without the mention.</summary>
    public JsonObject GroupChatMention(TeamsFakeConversation chat, TeamsUser from, string text) =>
        Message(chat, chat.Id, from, text, mention: true, entities: [], channelData: new JsonObject
        {
            ["tenant"] = Tenant(chat.TenantId), ["chat"] = new JsonObject { ["id"] = chat.Id }
        });

    /// <summary>
    /// A message mentioning the bot in a channel thread: a new root post when <paramref name="rootId"/> is null, a reply otherwise. The
    /// conversation ID is the channel ID with <c>;messageid=</c> and the root's ID; <c>channelData.replyChain.id</c> is the root's ID.
    /// </summary>
    public JsonObject ChannelMention(TeamsFakeConversation channel, TeamsUser from, string text, string? rootId = null)
    {
        var team = channel.Team!;
        var id = NextId();
        var root = rootId ?? id;
        var activity = Message(channel, TeamsFake.ChannelThread(channel, root), from, text, mention: true, entities: [], channelData: new JsonObject
        {
            ["teamsChannelId"] = channel.Id, ["teamsTeamId"] = team.Id, ["channel"] = new JsonObject { ["id"] = channel.Id },
            ["team"] = new JsonObject { ["aadGroupId"] = team.AadGroupId, ["id"] = team.Id }, ["tenant"] = Tenant(channel.TenantId),
            ["replyChain"] = new JsonObject { ["id"] = root }
        });
        activity["id"] = id;
        return activity;
    }

    /// <summary>
    /// A message in a Microsoft 365 Copilot conversation: a group chat with <c>productContext: COPILOT</c>, a mention entity without an
    /// <c>&lt;at&gt;</c> tag in the text, and a <c>ProductInfo</c> entity.
    /// </summary>
    public JsonObject CopilotMessage(TeamsFakeConversation chat, TeamsUser from, string text)
    {
        var mention = new JsonObject
        {
            ["mentioned"] = new JsonObject { ["id"] = bot.BotId, ["name"] = bot.Name }, ["text"] = $"<at>{bot.Name}</at>", ["type"] = "mention"
        };
        return Message(chat, chat.Id, from, text, mention: false, entities: [mention, ClientInfo(), new JsonObject { ["type"] = "ProductInfo", ["id"] = "COPILOT" }],
            channelData: new JsonObject { ["tenant"] = Tenant(chat.TenantId), ["productContext"] = "COPILOT" });
    }

    /// <summary>An <c>installationUpdate</c> with <c>action</c> <c>add</c>, <c>remove</c> or <c>upgrade</c>, sent from the installing user.</summary>
    public JsonObject InstallationUpdate(TeamsFakeConversation conversation, TeamsUser from, string action)
    {
        var activity = Event("installationUpdate", conversation, conversation.Team?.Id ?? conversation.Id, from);
        activity["action"] = action;
        var channelData = ChannelData(conversation);
        channelData["settings"] = new JsonObject { ["selectedChannel"] = new JsonObject { ["id"] = conversation.Team?.Id ?? conversation.Id } };
        channelData["source"] = new JsonObject { ["name"] = "message" };
        activity["channelData"] = channelData;
        return activity;
    }

    /// <summary>
    /// A <c>conversationUpdate</c> adding or removing members; in a team it is the General channel's, with <c>eventType</c>
    /// <c>teamMemberAdded</c> or <c>teamMemberRemoved</c>.
    /// </summary>
    public JsonObject ConversationUpdate(TeamsFakeConversation conversation, TeamsUser from, IEnumerable<string>? added = null, IEnumerable<string>? removed = null)
    {
        var activity = Event("conversationUpdate", conversation, conversation.Team?.Id ?? conversation.Id, from);
        if (added is not null) activity["membersAdded"] = new JsonArray([.. added.Select(id => (JsonNode)new JsonObject { ["id"] = id })]);
        if (removed is not null) activity["membersRemoved"] = new JsonArray([.. removed.Select(id => (JsonNode)new JsonObject { ["id"] = id })]);
        var channelData = ChannelData(conversation);
        if (conversation.Team is { } team)
        {
            channelData["eventType"] = removed is not null ? "teamMemberRemoved" : "teamMemberAdded";
            channelData["team"] = new JsonObject { ["aadGroupId"] = team.AadGroupId, ["name"] = team.Name, ["id"] = team.Id };
        }
        activity["channelData"] = channelData;
        return activity;
    }

    /// <summary>The feedback invoke <c>message/submitAction</c> for the answer <paramref name="replyToId"/>; Teams expects an empty 200.</summary>
    public JsonObject FeedbackInvoke(TeamsFakeConversation conversation, TeamsUser from, string replyToId, string reaction, string feedbackText)
    {
        var activity = Event("invoke", conversation, conversation.Id, from);
        activity["name"] = "message/submitAction";
        activity["replyToId"] = replyToId;
        activity["value"] = new JsonObject
        {
            ["actionName"] = "feedback",
            ["actionValue"] = new JsonObject { ["reaction"] = reaction, ["feedback"] = new JsonObject { ["feedbackText"] = feedbackText }.ToJsonString() }
        };
        activity["channelData"] = ChannelData(conversation);
        return activity;
    }

    private JsonObject Message(TeamsFakeConversation conversation, string conversationId, TeamsUser from, string text, bool mention, JsonObject[] entities, JsonObject channelData)
    {
        var body = mention ? $"<at>{bot.Name}</at> {text}" : text;
        var list = new JsonArray();
        if (mention)
            list.Add(new JsonObject
            {
                ["mentioned"] = new JsonObject { ["id"] = bot.BotId, ["name"] = bot.Name }, ["text"] = $"<at>{bot.Name}</at>", ["type"] = "mention"
            });
        foreach (var entity in entities) list.Add(entity);
        var html = mention
            ? $"<span itemscope=\"\" itemtype=\"http://schema.skype.com/Mention\" itemid=\"0\">{bot.Name}</span> {text}" : $"<p>{text}</p>";
        return new JsonObject
        {
            ["text"] = body, ["textFormat"] = "plain",
            ["attachments"] = new JsonArray(new JsonObject { ["contentType"] = "text/html", ["content"] = html }),
            ["type"] = "message", ["timestamp"] = fake.Time.GetUtcNow().ToString("O"), ["id"] = NextId(), ["channelId"] = "msteams",
            ["serviceUrl"] = fake.ServiceUrl(conversation.TenantId).ToString(), ["from"] = From(from),
            ["conversation"] = Conversation(conversation, conversationId), ["recipient"] = Recipient(), ["entities"] = list,
            ["channelData"] = channelData, ["locale"] = "en-US"
        };
    }

    private JsonObject Event(string type, TeamsFakeConversation conversation, string conversationId, TeamsUser from) => new()
    {
        ["type"] = type, ["timestamp"] = fake.Time.GetUtcNow().ToString("O"), ["id"] = "f:" + Guid.NewGuid(), ["channelId"] = "msteams",
        ["serviceUrl"] = fake.ServiceUrl(conversation.TenantId).ToString(),
        ["from"] = new JsonObject { ["id"] = from.Id, ["aadObjectId"] = from.AadObjectId },
        ["conversation"] = Conversation(conversation, conversationId), ["recipient"] = Recipient()
    };

    private static JsonObject Conversation(TeamsFakeConversation conversation, string id)
    {
        var node = new JsonObject();
        if (conversation.Type != TeamsConversationType.Personal) node["isGroup"] = true;
        node["conversationType"] = conversation.Type switch
        {
            TeamsConversationType.Personal => "personal", TeamsConversationType.GroupChat => "groupChat", _ => "channel"
        };
        node["tenantId"] = conversation.TenantId;
        node["id"] = id;
        if (conversation.Name is not null && conversation.Type == TeamsConversationType.GroupChat) node["name"] = conversation.Name;
        return node;
    }

    private static JsonObject ChannelData(TeamsFakeConversation conversation)
    {
        var data = new JsonObject { ["tenant"] = Tenant(conversation.TenantId) };
        if (conversation.Type == TeamsConversationType.GroupChat) data["chat"] = new JsonObject { ["id"] = conversation.Id };
        if (conversation.Copilot) data["productContext"] = "COPILOT";
        return data;
    }

    private static JsonObject From(TeamsUser user) => new() { ["id"] = user.Id, ["name"] = user.Name, ["aadObjectId"] = user.AadObjectId };
    private JsonObject Recipient() => new() { ["id"] = bot.BotId, ["name"] = bot.Name };
    private static JsonObject Tenant(string tenantId) => new() { ["id"] = tenantId };
    private static JsonObject ClientInfo() => new()
    {
        ["locale"] = "en-US", ["country"] = "US", ["platform"] = "Web", ["timezone"] = "Europe/Warsaw", ["type"] = "clientInfo"
    };
    private string NextId() => Interlocked.Increment(ref _nextId).ToString();
}
