using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Teams.Apps;
using Microsoft.Teams.Apps.Schema.Entities;
using Microsoft.Teams.Core.Schema;
using Microsoft.Teams.Core;
using Microsoft.Teams.Core.Http;

namespace Corfedo.Features.Integrations.Teams.Client;

/// <summary>A Bot Connector refusal: the status, Teams' error code and message, and <c>Retry-After</c>.</summary>
public sealed class TeamsRefusal(HttpStatusCode status, string? code, string reason, TimeSpan? retryAfter)
    : Exception($"Teams refused the call: {(int)status} {code}")
{
    public HttpStatusCode Status { get; } = status;
    public string? Code { get; } = code;
    public string Reason { get; } = reason;
    public TimeSpan? RetryAfter { get; } = retryAfter;

    /// <summary>The agent is no longer in the conversation, or an administrator blocked it: nothing more is sent there.</summary>
    public bool Removed => Code is "BotNotInConversationRoster" or "BotDisabledByAdmin";

    /// <summary>The user removed the app from their personal scope, which blocks the agent's messages to them.</summary>
    public bool Blocked => Code == "ConversationBlockedByUser";

    /// <summary>The bearer token was refused.</summary>
    public bool Unauthorized => Status == HttpStatusCode.Unauthorized;
}

/// <summary>A standard channel of a team as the Bot Connector lists it; the General channel has no name.</summary>
public sealed record TeamsTeamChannel
{
    public required string Id { get; init; }
    public string? Name { get; init; }
}

/// <summary>
/// The Bot Connector calls of every Teams app over one <see cref="HttpClient"/>
/// (https://learn.microsoft.com/azure/bot-service/rest-api/bot-framework-rest-connector-api-reference), through
/// <c>Microsoft.Teams.Core</c>'s <see cref="ConversationClient"/>. Each call names the conversation's <c>serviceUrl</c> and carries the
/// app's token; a refused response is a <see cref="TeamsRefusal"/>. The client logs request bodies at <c>Trace</c>, which the composition
/// keeps off.
/// </summary>
public sealed class TeamsConnector(HttpClient http, ILogger<ConversationClient> logger)
{
    private readonly ConversationClient _client = new(http, logger);

    /// <summary>
    /// Sends an activity to the conversation; a targeted one is shown only to its recipient. With <paramref name="threadRootId"/> the activity
    /// goes to the thread under that top-level message (<c>POST {serviceUrl}/v3/conversations/{id}/replyChains/{rootId}</c>,
    /// https://learn.microsoft.com/microsoftteams/platform/bots/how-to/conversations/agent-chat-threads), and the conversation is named by the
    /// chat's ID (<c>channelData.chat.id</c>). The sent activity's ID; null when Teams returns none.
    /// </summary>
    public async Task<string?> SendAsync(string token, Uri serviceUrl, string conversationId, MessageActivityInput activity, bool targeted,
        CancellationToken cancellationToken, string? threadRootId = null)
    {
        if (threadRootId is null)
            return (await _client.SendActivityAsync(conversationId, activity, serviceUrl, targeted, customHeaders: Bearer(token), cancellationToken: cancellationToken))?.Id;
        // The package marks its reply chain call experimental while Teams has threads in preview.
#pragma warning disable ExperimentalTeamsThreading
        var sent = await _client.SendReplyChainActivityAsync(conversationId, threadRootId, activity, serviceUrl, targeted, customHeaders: Bearer(token),
            cancellationToken: cancellationToken);
#pragma warning restore ExperimentalTeamsThreading
        return sent?.Id;
    }

    /// <summary>
    /// A stream request (https://learn.microsoft.com/microsoftteams/platform/bots/streaming-ux): a <c>typing</c> activity with the stream's
    /// information carrying an informative update, in <paramref name="format"/>. Without a stream ID it opens the stream with sequence 1 and
    /// returns the stream's ID; an update returns null. Teams drops an update whose sequence is not above the last one it accepted and answers it
    /// as it answers an accepted one, so the caller keeps the sequence. A stream that answers a message replies to it.
    /// </summary>
    public async Task<string?> StreamAsync(string token, Uri serviceUrl, string conversationId, string? replyToId, string? streamId, int sequence,
        string text, TextFormat format, CancellationToken cancellationToken)
    {
        var activity = new MessageActivityInput { Type = ActivityType.Typing, ReplyToId = replyToId }.WithText(text, format).AddEntity(new StreamInfoEntity
        {
            StreamId = streamId, StreamType = StreamTypes.Informative, StreamSequence = sequence
        });
        var sent = await _client.SendActivityAsync(conversationId, activity, serviceUrl, false, customHeaders: Bearer(token), cancellationToken: cancellationToken);
        return streamId is null ? sent?.Id ?? throw new TeamsRefusal(HttpStatusCode.OK, null, "Teams opened no stream.", null) : null;
    }

    /// <summary>
    /// Ends a stream with its final message, which keeps the stream's ID and replaces what the stream showed. Teams returns no ID for it.
    /// </summary>
    public async Task FinishStreamAsync(string token, Uri serviceUrl, string conversationId, string streamId, MessageActivityInput message,
        CancellationToken cancellationToken) =>
        await _client.SendActivityAsync(conversationId, message.AddEntity(new StreamInfoEntity { StreamId = streamId, StreamType = StreamTypes.Final }),
            serviceUrl, false, customHeaders: Bearer(token), cancellationToken: cancellationToken);

    /// <summary>Replaces the text of an activity the app sent.</summary>
    public async Task UpdateAsync(string token, Uri serviceUrl, string conversationId, string activityId, MessageActivityInput activity, bool targeted,
        CancellationToken cancellationToken) =>
        await _client.UpdateActivityAsync(conversationId, activityId, activity, serviceUrl, targeted, customHeaders: Bearer(token),
            cancellationToken: cancellationToken);

    /// <summary>Deletes an activity the app sent.</summary>
    public async Task DeleteAsync(string token, Uri serviceUrl, string conversationId, string activityId, CancellationToken cancellationToken) =>
        await _client.DeleteActivityAsync(conversationId, activityId, serviceUrl, false, customHeaders: Bearer(token), cancellationToken: cancellationToken);

    /// <summary>
    /// The 1:1 chat of the app with a user of the tenant, created when it does not exist yet; Teams creates it for any member of a team the app
    /// is installed in.
    /// </summary>
    public async Task<string> PersonalChatAsync(string token, Uri serviceUrl, Guid applicationId, string userId, Guid tenantId,
        CancellationToken cancellationToken)
    {
        var tenant = tenantId.ToString("D");
        var created = await _client.CreateConversationAsync(new ConversationParameters
        {
            IsGroup = false, Bot = new ChannelAccount { Id = TeamsAddresses.BotId(applicationId) }, Members = [new ChannelAccount { Id = userId }],
            TenantId = tenant, ChannelData = new { tenant = new { id = tenant } }
        }, serviceUrl, customHeaders: Bearer(token), cancellationToken: cancellationToken);
        return created.Id ?? throw new TeamsRefusal(HttpStatusCode.OK, null, "Teams created no conversation.", null);
    }

    /// <summary>The standard channels of a team (<c>GET {serviceUrl}/v3/teams/{teamId}/conversations</c>).</summary>
    public async Task<IReadOnlyList<TeamsTeamChannel>> ChannelsAsync(string token, Uri serviceUrl, string teamId, CancellationToken cancellationToken)
    {
        var list = await _client.BotHttpClient.SendAsync<ChannelList>(HttpMethod.Get,
            $"{serviceUrl.AbsoluteUri.TrimEnd('/')}/v3/teams/{Uri.EscapeDataString(teamId)}/conversations",
            options: new BotRequestOptions { CustomHeaders = Bearer(token), OperationDescription = "listing a team's channels" }, cancellationToken: cancellationToken);
        return [.. (list?.Conversations ?? []).Where(x => x.Id is { Length: > 0 }).Select(x => new TeamsTeamChannel { Id = x.Id!, Name = x.Name })];
    }

    /// <summary>A team's name (<c>GET {serviceUrl}/v3/teams/{teamId}</c>).</summary>
    public async Task<string?> TeamNameAsync(string token, Uri serviceUrl, string teamId, CancellationToken cancellationToken) =>
        (await _client.BotHttpClient.SendAsync<ChannelEntry>(HttpMethod.Get, $"{serviceUrl.AbsoluteUri.TrimEnd('/')}/v3/teams/{Uri.EscapeDataString(teamId)}",
            options: new BotRequestOptions { CustomHeaders = Bearer(token), OperationDescription = "reading a team" }, cancellationToken: cancellationToken))?.Name;

    private static Dictionary<string, string> Bearer(string token) => new() { ["Authorization"] = "Bearer " + token };

    private sealed class ChannelList
    {
        [JsonPropertyName("conversations")] public List<ChannelEntry>? Conversations { get; set; }
    }

    private sealed class ChannelEntry
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
    }
}

/// <summary>Turns a refused Bot Connector response into a <see cref="TeamsRefusal"/> before the package reads it, which drops
/// <c>Retry-After</c>.</summary>
public sealed class TeamsRefusals : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            // The error's details are optional: a body that is not JSON, or whose error is not an object, still gives the status.
            JsonObject? error = null;
            try
            {
                error = JsonNode.Parse(body) is JsonObject json ? json["error"] as JsonObject : null;
            }
            catch (JsonException) { }
            var code = error?["code"] is JsonValue c && c.TryGetValue<string>(out var text) ? text : null;
            var message = error?["message"] is JsonValue m && m.TryGetValue<string>(out var reason) ? reason : "";
            var retryAfter = response.Headers.RetryAfter is { } header
                ? header.Delta ?? (header.Date is { } date ? date - DateTimeOffset.UtcNow : null) : null;
            throw new TeamsRefusal(response.StatusCode, code, message, retryAfter);
        }
    }
}
