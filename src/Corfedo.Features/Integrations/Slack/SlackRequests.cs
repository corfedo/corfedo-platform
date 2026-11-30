using System.Text.Json.Nodes;
using Corfedo.Contracts.Integrations;
using Corfedo.Features.Integrations.Slack.Client;

namespace Corfedo.Features.Integrations.Slack;

/// <summary>
/// A request from Slack as the inbox records it: a request with <see cref="Kind"/> is recorded under <see cref="DeduplicationKey"/> with
/// <see cref="Payload"/>; one without is acknowledged without a record. <see cref="AppId"/> is the payload's <c>api_app_id</c>, <see cref="Team"/>
/// the workspace it came from, <see cref="Question"/> where a question came from; <see cref="Challenge"/> answers a URL verification.
/// </summary>
public sealed record SlackRequest
{
    public string? AppId { get; init; }
    public string? Team { get; init; }
    public IntegrationInboundKind? Kind { get; init; }
    public string? DeduplicationKey { get; init; }
    public IntegrationQuestionSource? Question { get; init; }
    public string? Payload { get; init; }
    public string? Challenge { get; init; }
}

/// <summary>
/// The requests both ingress modes record, from the JSON Slack sends: an event callback (an HTTP body, or an <c>events_api</c> envelope's
/// payload) by <c>event_id</c>, a <c>block_actions</c> interaction other than a click on a <see cref="SlackButton"/> and a slash command by
/// <c>trigger_id</c>. A null result is malformed. The payload is recorded as received when the caller has its text, otherwise as the parsed
/// JSON. An event callback is a question by <see cref="Question"/>; interactions and commands never are.
/// </summary>
public static class SlackRequests
{
    private const int MaximumChallengeLength = 256;

    public static SlackRequest? Callback(JsonObject? json, string? received = null)
    {
        var type = Text(json, "type");
        if (type == "url_verification")
            return Text(json, "challenge") is { Length: > 0 and <= MaximumChallengeLength } challenge ? new SlackRequest { Challenge = challenge } : null;
        if (type == "event_callback")
            return Key(Text(json, "event_id")) is { } eventId
                ? new SlackRequest
                {
                    AppId = Text(json, "api_app_id"), Team = Text(json, "team_id"), Kind = IntegrationInboundKind.Event, DeduplicationKey = eventId,
                    Question = Question(json!), Payload = received ?? json!.ToJsonString()
                }
                : null;
        // Other callbacks, such as app_rate_limited, are acknowledged without a record.
        return type is { Length: > 0 } ? new SlackRequest { AppId = Text(json, "api_app_id") } : null;
    }

    public static SlackRequest? Interaction(JsonObject? interaction, string? received = null)
    {
        if (interaction is null) return null;
        // Interaction types other than block_actions have no defined identity and are acknowledged without a record, as are clicks on
        // buttons that only open a page.
        if (Text(interaction, "type") != "block_actions"
            || interaction["actions"] is JsonArray { Count: > 0 } actions && actions.All(x => Text(x as JsonObject, "action_id") == SlackButton.Action))
            return new SlackRequest { AppId = Text(interaction, "api_app_id") };
        return Key(Text(interaction, "trigger_id")) is { } trigger
            ? new SlackRequest
            {
                AppId = Text(interaction, "api_app_id"), Team = Text(interaction["team"] as JsonObject, "id"), Kind = IntegrationInboundKind.BlockActions,
                DeduplicationKey = trigger,
                Payload = received ?? interaction.ToJsonString()
            }
            : null;
    }

    /// <summary>A slash command, its fields as one object.</summary>
    public static SlackRequest? Command(JsonObject command) =>
        Text(command, "command") is not null && Key(Text(command, "trigger_id")) is { } trigger
            ? new SlackRequest
            {
                AppId = Text(command, "api_app_id"), Team = Text(command, "team_id"), Kind = IntegrationInboundKind.SlashCommand, DeduplicationKey = trigger,
                Payload = command.ToJsonString()
            }
            : null;

    /// <summary>
    /// Where the event callback's question came from: a direct message from a person, or a mention of the app. Edits, bot messages and other
    /// message subtypes, and every other event, are not questions.
    /// </summary>
    public static IntegrationQuestionSource? Question(JsonObject callback)
    {
        if (callback["event"] is not JsonObject @event || @event["subtype"] is not null || @event["bot_id"] is not null) return null;
        return Text(@event, "type") switch
        {
            "message" when Text(@event, "channel_type") == "im" => IntegrationQuestionSource.DirectMessage,
            "app_mention" => IntegrationQuestionSource.ChannelMention,
            _ => null
        };
    }

    private static string? Key(string? key) => key is { Length: > 0 and <= InboundRequest.MaximumDeduplicationKeyLength } ? key : null;

    private static string? Text(JsonObject? json, string name) =>
        json?[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
