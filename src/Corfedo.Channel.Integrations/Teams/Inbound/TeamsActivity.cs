using System.Text.Json;
using System.Text.Json.Nodes;
using Corfedo.Data.Entities.Integrations;

namespace Corfedo.Channel.Integrations.Teams.Inbound;

/// <summary>
/// What processing reads of a recorded Teams activity (https://learn.microsoft.com/microsoftteams/platform/bots/how-to/conversations/conversation-messages):
/// its type and ID, the conversation with its <c>serviceUrl</c>, kind and Entra tenant, the sender with their Entra object ID and name, and per
/// type the channel and team, the <c>installationUpdate</c> action and the members a <c>conversationUpdate</c> removed. A
/// conversation of the Microsoft 365 Copilot product context is a Copilot conversation; a channel conversation names its channel and team, and
/// a personal chat message its thread (https://learn.microsoft.com/microsoftteams/platform/bots/how-to/conversations/agent-chat-threads).
/// </summary>
public sealed record TeamsActivity
{
    /// <summary>The separator between a channel's ID and its thread's root message in a channel thread's conversation ID.</summary>
    public const string ThreadSeparator = ";messageid=";

    public required string Type { get; init; }
    public required string Id { get; init; }
    public required Uri ServiceUrl { get; init; }
    public required string ConversationId { get; init; }
    public required TeamsConversationKind Kind { get; init; }
    public required Guid TenantId { get; init; }
    public required string FromId { get; init; }
    public string? FromAadObjectId { get; init; }
    public string FromName { get; init; } = "";
    /// <summary>A channel conversation's channel, without the thread.</summary>
    public string? ChannelId { get; init; }
    /// <summary>The team of a channel conversation: its ID, which is its General channel's.</summary>
    public string? TeamId { get; init; }
    public string? Action { get; init; }
    public IReadOnlyList<string> MembersRemoved { get; init; } = [];
    /// <summary>
    /// The thread of a personal chat message that names its chat and the top-level message its thread hangs from, both within the lengths a
    /// conversation is keyed by. Inbound keeps it only for an installation that answers personal chats in threads.
    /// </summary>
    public TeamsChatThread? Thread { get; init; }

    /// <summary>The activity of a recorded payload; null when it is not one Teams sends.</summary>
    public static TeamsActivity? Parse(string payload)
    {
        JsonObject? activity;
        try { activity = JsonNode.Parse(payload) as JsonObject; }
        catch (JsonException) { return null; }
        var conversation = activity?["conversation"] as JsonObject;
        var channelData = activity?["channelData"] as JsonObject;
        var from = activity?["from"] as JsonObject;
        if (Value(activity, "type") is not { } type || Value(activity, "id") is not { } id || Value(conversation, "id") is not { } conversationId
            || !Uri.TryCreate(Value(activity, "serviceUrl"), UriKind.Absolute, out var serviceUrl) || serviceUrl.Scheme != Uri.UriSchemeHttps
            || serviceUrl.AbsoluteUri.Length > TeamsLimits.MaximumServiceUrlLength
            || conversationId.Length > IntegrationConversationIds.MaximumChannelLength
            || !Guid.TryParse(Value(conversation, "tenantId"), out var tenant) || Value(from, "id") is not { Length: <= TeamsLimits.MaximumUserIdLength } fromId)
            return null;
        var kind = Value(channelData, "productContext") == "COPILOT" ? TeamsConversationKind.Copilot : Value(conversation, "conversationType") switch
        {
            "personal" => TeamsConversationKind.Personal, "groupChat" => TeamsConversationKind.GroupChat, "channel" => TeamsConversationKind.Channel,
            _ => (TeamsConversationKind?)null
        };
        if (kind is null) return null;
        var team = Value(channelData?["team"] as JsonObject, "id");
        var channel = Value(channelData?["channel"] as JsonObject, "id") ?? conversationId.Split(ThreadSeparator, 2)[0];
        if (kind == TeamsConversationKind.Channel && (team ?? channel) is not { Length: <= IntegrationConversationIds.MaximumChannelLength }) return null;
        return new()
        {
            Type = type, Id = id, ServiceUrl = serviceUrl, ConversationId = conversationId, Kind = kind.Value, TenantId = tenant, FromId = fromId,
            FromAadObjectId = Guid.TryParse(Value(from, "aadObjectId"), out var aad) ? aad.ToString("D") : null, FromName = Value(from, "name") ?? "",
            Action = Value(activity, "action"),
            ChannelId = kind == TeamsConversationKind.Channel ? channel : null,
            // An installationUpdate in a team names no team: its conversation is the team's General channel, whose ID is the team's.
            TeamId = kind == TeamsConversationKind.Channel ? team ?? channel : null,
            MembersRemoved = activity!["membersRemoved"] is JsonArray removed
                ? [.. removed.OfType<JsonObject>().Select(x => Value(x, "id")).OfType<string>()] : [],
            Thread = kind == TeamsConversationKind.Personal
                && Value(channelData?["chat"] as JsonObject, "id") is { Length: <= IntegrationConversationIds.MaximumChannelLength } chat
                && Value(channelData?["replyChain"] as JsonObject, "id") is { Length: <= IntegrationConversationIds.MaximumThreadLength } root
                    ? new() { ChatId = chat, RootId = root } : null
        };
    }

    /// <summary>The question without the mentions of the bot, as Teams marks them in the text.</summary>
    public static string Question(string payload, string botId, int maximumLength)
    {
        var activity = JsonNode.Parse(payload) as JsonObject;
        var text = Value(activity, "text") ?? "";
        if (activity?["entities"] is JsonArray entities)
            foreach (var mention in entities.OfType<JsonObject>().Where(x => Value(x, "type") == "mention"
                         && string.Equals(Value(x["mentioned"] as JsonObject, "id"), botId, StringComparison.OrdinalIgnoreCase)))
                if (Value(mention, "text") is { } tag) text = text.Replace(tag, "", StringComparison.Ordinal);
        text = text.Trim();
        return text.Length <= maximumLength ? text : text[..maximumLength];
    }

    /// <summary>Whether the conversation is the requester's own chat with the agent, where every reply is private.</summary>
    public bool Private => Kind is TeamsConversationKind.Personal or TeamsConversationKind.Copilot;

    /// <summary>
    /// What the message's session, binding and delivery are keyed by: the chat and root of a personal chat thread, otherwise the conversation
    /// ID, which names a channel's thread, with no thread.
    /// </summary>
    public (string ChannelId, string ThreadId) Key => Thread is { } thread ? (thread.ChatId, thread.RootId) : (ConversationId, "");

    /// <summary>Whether the message was written in a personal chat thread, under its top-level message.</summary>
    public bool ThreadReply => Thread is { } thread && thread.RootId != Id;

    private static string? Value(JsonObject? node, string name) =>
        node?[name] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;
}

/// <summary>
/// A thread of a personal chat: the chat as Teams names it for threads (<c>channelData.chat.id</c>, not the conversation ID) and the top-level
/// message the thread hangs from (<c>channelData.replyChain.id</c>), which is a top-level message's own ID.
/// </summary>
public sealed record TeamsChatThread
{
    public required string ChatId { get; init; }
    public required string RootId { get; init; }
}
