using System.Text.Json.Nodes;

namespace Corfedo.Testing.Slack;

/// <summary>
/// Inbound payloads in the shapes of Slack's event and interaction references. HTTP ingress sends them signed through
/// <see cref="SlackIngressDriver"/>; Socket Mode sends the same objects as envelope payloads.
/// </summary>
public static class SlackPayloads
{
    // https://docs.slack.dev/apis/events-api#callback-field — the outer event wrapper.
    public static JsonObject EventCallback(string appId, string teamId, string eventId, JsonObject @event, string botUserId = "UBOT",
        long? eventTime = null) => new()
    {
        ["token"] = "verification-token-unused", ["team_id"] = teamId, ["api_app_id"] = appId, ["event"] = @event,
        ["type"] = "event_callback", ["event_id"] = eventId, ["event_time"] = eventTime ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        ["event_context"] = $"EC{eventId}",
        ["authorizations"] = new JsonArray(new JsonObject
        {
            ["enterprise_id"] = null, ["team_id"] = teamId, ["user_id"] = botUserId, ["is_bot"] = true, ["is_enterprise_install"] = false
        }),
        ["is_ext_shared_channel"] = false, ["context_team_id"] = teamId, ["context_enterprise_id"] = null
    };

    // https://docs.slack.dev/apis/events-api/using-http-request-urls#handshake
    public static JsonObject UrlVerification(string challenge) => new()
    {
        ["token"] = "verification-token-unused", ["challenge"] = challenge, ["type"] = "url_verification"
    };

    // https://docs.slack.dev/reference/events/message.im
    public static JsonObject MessageIm(string channel, string user, string text, string ts, string? threadTs = null) => new()
    {
        ["type"] = "message", ["channel"] = channel, ["user"] = user, ["text"] = text, ["ts"] = ts, ["thread_ts"] = threadTs,
        ["event_ts"] = ts, ["channel_type"] = "im"
    };

    // https://docs.slack.dev/reference/events/app_mention
    public static JsonObject AppMention(string channel, string user, string text, string ts, string? threadTs = null) => new()
    {
        ["type"] = "app_mention", ["user"] = user, ["text"] = text, ["ts"] = ts, ["thread_ts"] = threadTs, ["channel"] = channel, ["event_ts"] = ts
    };

    // https://docs.slack.dev/reference/events/agent_session_stopped
    public static JsonObject AgentSessionStopped(string channel, string threadTs, string user, params string[] streamingMessageTs) => new()
    {
        ["channel"] = channel, ["event_ts"] = EventTs(), ["streaming_message_ts"] = new JsonArray([.. streamingMessageTs.Select(ts => JsonValue.Create(ts))]),
        ["thread_ts"] = threadTs, ["type"] = "agent_session_stopped", ["user"] = user
    };

    // https://docs.slack.dev/reference/events/app_context_changed
    public static JsonObject AppContextChanged(string channelId, string teamId) => new()
    {
        ["type"] = "app_context_changed",
        ["context"] = new JsonObject
        {
            ["entities"] = new JsonArray(new JsonObject { ["type"] = "slack#/types/channel_id", ["value"] = channelId, ["team_id"] = teamId })
        }
    };

    // https://docs.slack.dev/reference/events/app_home_opened — tab is "home" or "messages".
    public static JsonObject AppHomeOpened(string user, string channel, string tab) => new()
    {
        ["type"] = "app_home_opened", ["user"] = user, ["channel"] = channel, ["event_ts"] = EventTs(), ["tab"] = tab
    };

    // https://docs.slack.dev/reference/events/app_uninstalled
    public static JsonObject AppUninstalled() => new() { ["type"] = "app_uninstalled" };

    // https://docs.slack.dev/reference/events/tokens_revoked — user IDs whose OAuth (user) and bot tokens were revoked.
    public static JsonObject TokensRevoked(string[] bot, string[] oauth) => new()
    {
        ["type"] = "tokens_revoked",
        ["tokens"] = new JsonObject
        {
            ["oauth"] = new JsonArray([.. oauth.Select(id => JsonValue.Create(id))]), ["bot"] = new JsonArray([.. bot.Select(id => JsonValue.Create(id))])
        }
    };

    // https://docs.slack.dev/reference/interaction-payloads/block_actions-payload — a button in a message of a thread.
    public static JsonObject BlockActions(string appId, string teamId, string userId, string triggerId, string channel, string messageTs,
        string? threadTs, string actionId, string value, string blockId = "feedback") => new()
    {
        ["type"] = "block_actions", ["team"] = new JsonObject { ["id"] = teamId, ["domain"] = "test" },
        ["user"] = new JsonObject { ["id"] = userId, ["username"] = "user", ["team_id"] = teamId },
        ["api_app_id"] = appId, ["token"] = "verification-token-unused",
        ["container"] = new JsonObject
        {
            ["type"] = "message", ["message_ts"] = messageTs, ["channel_id"] = channel, ["is_ephemeral"] = false, ["thread_ts"] = threadTs
        },
        ["trigger_id"] = triggerId, ["channel"] = new JsonObject { ["id"] = channel, ["name"] = "directmessage" },
        ["message"] = new JsonObject { ["type"] = "message", ["text"] = "answer", ["ts"] = messageTs, ["thread_ts"] = threadTs, ["bot_id"] = "BBOT" },
        ["response_url"] = $"https://hooks.slack.test/actions/{appId}/1/x",
        ["actions"] = new JsonArray(new JsonObject
        {
            ["action_id"] = actionId, ["block_id"] = blockId, ["text"] = new JsonObject { ["type"] = "plain_text", ["text"] = "Helpful" },
            ["value"] = value, ["type"] = "button", ["action_ts"] = EventTs()
        })
    };

    // https://docs.slack.dev/interactivity/implementing-slash-commands#app_command_handling — the fields Slack posts.
    // HTTP ingress sends them form-encoded; Socket Mode sends them as this JSON object.
    public static JsonObject SlashCommand(string appId, string teamId, string channelId, string userId, string command, string text, string triggerId) => new()
    {
        ["token"] = "verification-token-unused", ["team_id"] = teamId, ["team_domain"] = "test", ["channel_id"] = channelId,
        ["channel_name"] = "directmessage", ["user_id"] = userId, ["user_name"] = "user", ["command"] = command, ["text"] = text,
        ["api_app_id"] = appId, ["is_enterprise_install"] = "false", ["response_url"] = $"https://hooks.slack.test/commands/{teamId}/1/x",
        ["trigger_id"] = triggerId
    };

    private static string EventTs() => $"{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}.{Random.Shared.Next(1_000_000):D6}";
}
