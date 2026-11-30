using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SlackAppIngress = Corfedo.Data.Entities.Integrations.SlackAppIngress;
using IntegrationAppState = Corfedo.Data.Entities.Integrations.IntegrationAppState;
using Corfedo.Contracts.Integrations;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Snapshots;

namespace Corfedo.Features.Integrations.Slack;

/// <summary>
/// Acknowledged: the request is recorded, or was recorded before, or is of a kind that is acknowledged without a record. Challenge: a URL
/// verification, answered with its challenge. UnknownApp: no app has the request URL's ID. Unverified: the timestamp, the signature or the
/// payload's <c>api_app_id</c> does not match the app. Rejected: the app is disabled, uses Socket Mode, or does not accept this request yet.
/// Malformed: the body is not a request Slack sends.
/// </summary>
public enum SlackIngressStatus { Acknowledged, Challenge, UnknownApp, Unverified, Rejected, Malformed }

public sealed record SlackIngressResult
{
    public required SlackIngressStatus Status { get; init; }
    public string? Challenge { get; init; }
}

/// <summary>
/// HTTP ingress of a Slack app in the webhooks role (https://docs.slack.dev/apis/events-api/using-http-request-urls). The request URL's app
/// ID selects the signing secret before the body is trusted. Events (<c>event_id</c>), <c>block_actions</c> and slash commands
/// (<c>trigger_id</c>) are recorded in the inbox with their processing message before the acknowledgement. A failed commit is an
/// exception, so the caller answers with an error and Slack retries. Recorded payloads are JSON: the event callback as received, the
/// interaction's <c>payload</c> field, and a slash command's fields as one object, the shape Socket Mode delivers.
/// </summary>
public sealed class SlackIngress(SnapshotStore<Guid, SlackVerificationApp> apps, OperationInvoker destination, TimeProvider time)
{
    public const int MaximumBodyBytes = 1024 * 1024;

    public async Task<SlackIngressResult> HandleAsync(Guid appId, string? timestamp, string? signature, string? contentType, byte[] body,
        CancellationToken cancellationToken)
    {
        var app = await apps.GetAsync(appId, cancellationToken);
        if (app is null) return new() { Status = SlackIngressStatus.UnknownApp };
        var now = time.GetUtcNow();
        if (app.SigningSecret is not { } secret || !SlackRequestSignature.Verify(secret, timestamp, signature, body, now))
            return new() { Status = SlackIngressStatus.Unverified };
        if (app.Ingress != SlackAppIngress.Http || app.State == IntegrationAppState.Disabled) return new() { Status = SlackIngressStatus.Rejected };

        if (Parse(contentType, body) is not { } request) return new() { Status = SlackIngressStatus.Malformed };
        if (request.Challenge is { } challenge)
        {
            // A signed verification is the check of a tenant app's signing secret.
            if (app is { TenantId: { } tenant, SigningSecretId: { } secretId })
                await destination.InvokeSystemAsync(new RecordSigningSecretCheck { TenantId = tenant, AppId = app.AppId, SecretId = secretId }, cancellationToken);
            return new() { Status = SlackIngressStatus.Challenge, Challenge = challenge };
        }
        if (request.AppId != app.SlackAppId) return new() { Status = SlackIngressStatus.Unverified };
        // A draft answers URL verification so the request URL can be verified during setup; it records nothing until it is ready.
        if (app.State != IntegrationAppState.Ready) return new() { Status = SlackIngressStatus.Rejected };
        if (request.Kind is not { } kind) return new() { Status = SlackIngressStatus.Acknowledged };

        await destination.InvokeSystemAsync(new RecordInboundRequest
        {
            Request = new()
            {
                AppId = app.AppId, Provider = IntegrationProviderKind.Slack, Kind = kind, DeduplicationKey = request.DeduplicationKey!, TenantId = app.TenantId,
                ExternalWorkspaceId = request.Team, Question = request.Question, Payload = request.Payload!
            }
        }, cancellationToken);
        return new() { Status = SlackIngressStatus.Acknowledged };
    }

    private static SlackRequest? Parse(string? contentType, byte[] body)
    {
        try
        {
            var media = contentType?.Split(';', 2)[0].Trim();
            if (string.Equals(media, "application/json", StringComparison.OrdinalIgnoreCase))
            {
                var text = Encoding.UTF8.GetString(body);
                return SlackRequests.Callback(JsonNode.Parse(text) as JsonObject, text);
            }
            if (!string.Equals(media, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)) return null;
            var form = Form(Encoding.UTF8.GetString(body));
            if (form.TryGetValue("payload", out var payload)) return SlackRequests.Interaction(JsonNode.Parse(payload) as JsonObject, payload);
            var command = new JsonObject();
            foreach (var (name, value) in form) command[name] = value;
            return SlackRequests.Command(command);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (UriFormatException)
        {
            return null;
        }
    }

    private static Dictionary<string, string> Form(string body)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            var name = Decode(separator < 0 ? pair : pair[..separator]);
            if (!fields.TryAdd(name, separator < 0 ? "" : Decode(pair[(separator + 1)..]))) throw new UriFormatException("A form field is repeated.");
        }
        return fields;
    }

    private static string Decode(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));
}
