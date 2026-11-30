using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Corfedo.Contracts.Integrations;
using IntegrationAppState = Corfedo.Data.Entities.Integrations.IntegrationAppState;
using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Snapshots;

namespace Corfedo.Features.Integrations.Teams;

/// <summary>
/// Recorded: the activity is recorded, or was recorded before. Acknowledged: an activity of a kind Corfedo does not record. UnknownApp: no app
/// has the endpoint's ID. Unverified: the bearer token is missing or invalid for the app. Rejected: the app is a draft or disabled. Malformed:
/// the body is not an activity, or its two tenant IDs differ.
/// </summary>
public enum TeamsIngressStatus { Recorded, Acknowledged, UnknownApp, Unverified, Rejected, Malformed }

/// <summary>
/// The messaging endpoint of a Teams app in the webhooks role. The endpoint's app ID selects the Entra application the Bot Connector's token
/// must name before the body is trusted. Messages that ask Corfedo (personal chats and Microsoft 365 Copilot conversations, and mentions of
/// the bot in group chats and channels), <c>installationUpdate</c> and <c>conversationUpdate</c> are recorded in the inbox before the
/// acknowledgement, keyed by the conversation and activity IDs. Other activities, the feedback invoke among them, are acknowledged without a
/// record. A failed commit is an exception, so the caller answers with an error and Teams delivers the activity once more.
/// </summary>
public sealed class TeamsIngress(SnapshotStore<Guid, TeamsVerificationApp> apps, TeamsTokenVerifier verifier, OperationInvoker destination)
{
    public const int MaximumBodyBytes = 1024 * 1024;

    public async Task<TeamsIngressStatus> HandleAsync(Guid appId, string? authorization, byte[] body, CancellationToken cancellationToken)
    {
        var app = await apps.GetAsync(appId, cancellationToken);
        if (app is null) return TeamsIngressStatus.UnknownApp;
        JsonObject? activity;
        try
        {
            activity = JsonNode.Parse(Encoding.UTF8.GetString(body)) as JsonObject;
        }
        catch (JsonException)
        {
            activity = null;
        }
        var serviceUrl = Text(activity, "serviceUrl");
        if (app.ApplicationId is not { } applicationId || serviceUrl is null
            || !await verifier.VerifyAsync(authorization, applicationId.ToString("D"), serviceUrl, cancellationToken))
            return activity is null ? TeamsIngressStatus.Malformed : TeamsIngressStatus.Unverified;
        if (app.State != IntegrationAppState.Ready) return TeamsIngressStatus.Rejected;
        if (Classify(activity!, applicationId) is not { } request) return TeamsIngressStatus.Malformed;
        if (request.Record is false) return TeamsIngressStatus.Acknowledged;
        await destination.InvokeSystemAsync(new RecordInboundRequest
        {
            Request = new()
            {
                AppId = app.AppId, Provider = IntegrationProviderKind.Teams, Kind = IntegrationInboundKind.Activity, DeduplicationKey = request.DeduplicationKey,
                TenantId = app.TenantId, ExternalWorkspaceId = request.Tenant, Question = request.Question, Payload = Encoding.UTF8.GetString(body)
            }
        }, cancellationToken);
        return TeamsIngressStatus.Recorded;
    }

    /// <summary>What an activity is recorded as; null for a body that is not an activity Teams sends.</summary>
    internal static TeamsActivityRecord? Classify(JsonObject activity, Guid applicationId)
    {
        var conversation = activity["conversation"] as JsonObject;
        string? type = Text(activity, "type"), id = Text(activity, "id"), conversationId = Text(conversation, "id"), tenant = Text(conversation, "tenantId");
        var channelTenant = Text((activity["channelData"] as JsonObject)?["tenant"] as JsonObject, "id");
        if (type is null || id is null || conversationId is null || !Guid.TryParse(tenant, out var tenantId)
            || channelTenant is not null && (!Guid.TryParse(channelTenant, out var other) || other != tenantId))
            return null;
        var key = conversationId + "|" + id;
        if (key.Length > InboundRequest.MaximumDeduplicationKeyLength) return null;
        var record = new TeamsActivityRecord { DeduplicationKey = key, Tenant = tenantId.ToString("D"), Record = true };
        return type switch
        {
            "installationUpdate" or "conversationUpdate" => record,
            "message" => Question(activity, conversation!, applicationId) is { } question ? record with { Question = question } : record with { Record = false },
            _ => record with { Record = false }
        };
    }

    // Personal chats and Copilot conversations are direct messages; group chats and channels ask only when the bot is mentioned.
    private static IntegrationQuestionSource? Question(JsonObject activity, JsonObject conversation, Guid applicationId)
    {
        var copilot = Text(activity["channelData"] as JsonObject, "productContext") == "COPILOT";
        if (Text(conversation, "conversationType") == "personal" || copilot) return IntegrationQuestionSource.DirectMessage;
        var bot = TeamsAddresses.BotId(applicationId);
        return activity["entities"] is JsonArray entities && entities.OfType<JsonObject>().Any(x =>
            Text(x, "type") == "mention" && string.Equals(Text(x["mentioned"] as JsonObject, "id"), bot, StringComparison.OrdinalIgnoreCase))
            ? IntegrationQuestionSource.ChannelMention : null;
    }

    private static string? Text(JsonObject? node, string name) =>
        node?[name] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;
}

/// <summary>An activity's inbox key, its Entra tenant, the question it asks and whether it is recorded at all.</summary>
internal sealed record TeamsActivityRecord
{
    public required string DeduplicationKey { get; init; }
    public required string Tenant { get; init; }
    public IntegrationQuestionSource? Question { get; init; }
    public required bool Record { get; init; }
}
