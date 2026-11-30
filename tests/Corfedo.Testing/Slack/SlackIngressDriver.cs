using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Corfedo.Testing.Slack;

/// <summary>
/// Posts events, interactions and slash commands to a request URL as Slack does: signed with the app's signing secret
/// (https://docs.slack.dev/authentication/verifying-requests-from-slack). Events are retried up to three times after a
/// non-2xx response, a timeout or a failed connection, with <c>X-Slack-Retry-Num</c> and <c>X-Slack-Retry-Reason</c>
/// (https://docs.slack.dev/apis/events-api#retries); a response with <c>x-slack-no-retry: 1</c> stops them.
/// </summary>
public sealed class SlackIngressDriver(HttpClient http, string signingSecret, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Slack retries after 0 s, 1 min and 5 min; tests usually shorten the delays.</summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero];
    /// <summary>Slack treats a delivery as failed when the response takes longer than 3 seconds.</summary>
    public TimeSpan ResponseTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>An Events API callback or URL verification as JSON.</summary>
    public Task<SlackDelivery> SendEventAsync(Uri requestUrl, JsonObject body, SlackSigning? signing = null, CancellationToken cancellationToken = default)
    {
        signing ??= new();
        return DeliverAsync(requestUrl, WithAppId(body, signing).ToJsonString(), "application/json", signing, retry: true, cancellationToken);
    }

    /// <summary>An interaction payload in the <c>payload</c> form field (https://docs.slack.dev/interactivity/handling-user-interaction#payloads).</summary>
    public Task<SlackDelivery> SendInteractionAsync(Uri requestUrl, JsonObject payload, SlackSigning? signing = null, CancellationToken cancellationToken = default)
    {
        signing ??= new();
        var body = "payload=" + Uri.EscapeDataString(WithAppId(payload, signing).ToJsonString());
        return DeliverAsync(requestUrl, body, "application/x-www-form-urlencoded", signing, retry: false, cancellationToken);
    }

    /// <summary>A slash command, form-encoded.</summary>
    public Task<SlackDelivery> SendSlashCommandAsync(Uri requestUrl, JsonObject command, SlackSigning? signing = null, CancellationToken cancellationToken = default)
    {
        signing ??= new();
        var body = string.Join('&', WithAppId(command, signing).Select(field =>
            $"{Uri.EscapeDataString(field.Key)}={Uri.EscapeDataString(field.Value?.ToString() ?? "")}"));
        return DeliverAsync(requestUrl, body, "application/x-www-form-urlencoded", signing, retry: false, cancellationToken);
    }

    /// <summary><c>v0=</c> and the hex HMAC-SHA256 of <c>v0:{timestamp}:{body}</c> keyed with the signing secret.</summary>
    public static string Sign(string signingSecret, string timestamp, string body) =>
        "v0=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingSecret), Encoding.UTF8.GetBytes($"v0:{timestamp}:{body}")));

    private async Task<SlackDelivery> DeliverAsync(Uri requestUrl, string body, string contentType, SlackSigning signing, bool retry, CancellationToken cancellationToken)
    {
        var attempts = new List<SlackDeliveryAttempt>();
        string? reason = null;
        for (var attempt = 0; ; attempt++)
        {
            if (attempt > 0) await Task.Delay(RetryDelays[attempt - 1], _time, cancellationToken);
            var timestamp = (_time.GetUtcNow() + signing.TimestampSkew).ToUnixTimeSeconds().ToString();
            var signature = Sign(signing.SigningSecret ?? signingSecret, timestamp, body);
            if (signing.CorruptSignature) signature = signature[..^1] + (signature[^1] == '0' ? '1' : '0');
            using var request = new HttpRequestMessage(HttpMethod.Post, requestUrl) { Content = new StringContent(body, Encoding.UTF8) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            request.Headers.Add("X-Slack-Request-Timestamp", timestamp);
            request.Headers.Add("X-Slack-Signature", signature);
            if (attempt > 0) { request.Headers.Add("X-Slack-Retry-Num", attempt.ToString()); request.Headers.Add("X-Slack-Retry-Reason", reason); }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ResponseTimeout);
            var noRetry = false;
            try
            {
                using var response = await http.SendAsync(request, timeout.Token);
                var text = await response.Content.ReadAsStringAsync(timeout.Token);
                attempts.Add(new SlackDeliveryAttempt(attempt, reason, (int)response.StatusCode, text));
                if (response.IsSuccessStatusCode) break;
                noRetry = response.Headers.TryGetValues("x-slack-no-retry", out var values) && values.Contains("1");
                reason = "http_error";
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                attempts.Add(new SlackDeliveryAttempt(attempt, reason, null, null));
                reason = "http_timeout";
            }
            catch (HttpRequestException)
            {
                attempts.Add(new SlackDeliveryAttempt(attempt, reason, null, null));
                reason = "connection_failed";
            }
            if (!retry || noRetry || attempt == RetryDelays.Count) break;
        }
        return new SlackDelivery(attempts);
    }

    private static JsonObject WithAppId(JsonObject payload, SlackSigning signing)
    {
        var copy = (JsonObject)payload.DeepClone();
        if (signing.ApiAppId is not null) copy["api_app_id"] = signing.ApiAppId;
        return copy;
    }
}

/// <summary>
/// How a delivery is signed: a timestamp offset from the current time, a corrupted signature, another signing secret, or a
/// replaced <c>api_app_id</c> in the payload.
/// </summary>
public sealed record SlackSigning(TimeSpan TimestampSkew = default, bool CorruptSignature = false, string? SigningSecret = null, string? ApiAppId = null);

/// <summary>One attempt: its retry number, the retry reason it carried, and the response (null when none arrived).</summary>
public sealed record SlackDeliveryAttempt(int RetryNum, string? RetryReason, int? StatusCode, string? Body);

public sealed record SlackDelivery(IReadOnlyList<SlackDeliveryAttempt> Attempts)
{
    public SlackDeliveryAttempt Last => Attempts[^1];
}
