using System.Globalization;
using System.Text.Json;

namespace Corfedo.Ai.Providers.Connectivity;

/// <summary>
/// Google API error bodies (<c>{"error": {"code", "message", "status", "details": [...]}}</c>): the <c>google.rpc.ErrorInfo</c> reason and the
/// <c>google.rpc.RetryInfo</c> delay. Google answers an invalid API key with 400 and the reason <c>API_KEY_INVALID</c>, not with 401.
/// </summary>
internal static class GoogleErrors
{
    public const string ApiKeyInvalid = "API_KEY_INVALID";

    /// <summary>The ErrorInfo reason of an error body, or null.</summary>
    public static string? Reason(ReadOnlySpan<byte> body) =>
        Detail(body, "type.googleapis.com/google.rpc.ErrorInfo", "reason") is { ValueKind: JsonValueKind.String } reason ? reason.GetString() : null;

    /// <summary>The RetryInfo delay of an error body, such as <c>"37s"</c> or <c>"0.5s"</c>, or null.</summary>
    public static TimeSpan? RetryDelay(ReadOnlySpan<byte> body) =>
        Detail(body, "type.googleapis.com/google.rpc.RetryInfo", "retryDelay") is { ValueKind: JsonValueKind.String } delay
        && delay.GetString() is [.. var seconds, 's'] && double.TryParse(seconds, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
        && value >= 0 ? TimeSpan.FromSeconds(Math.Min(value, TimeSpan.MaxValue.TotalSeconds / 2)) : null;

    private static JsonElement? Detail(ReadOnlySpan<byte> body, string type, string property)
    {
        try
        {
            var reader = new Utf8JsonReader(body);
            using var document = JsonDocument.ParseValue(ref reader);
            if (document.RootElement is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("error", out var error)
                || error.ValueKind != JsonValueKind.Object || !error.TryGetProperty("details", out var details) || details.ValueKind != JsonValueKind.Array)
                return null;
            foreach (var detail in details.EnumerateArray())
                if (detail.ValueKind == JsonValueKind.Object && detail.TryGetProperty("@type", out var name) && name.ValueKind == JsonValueKind.String
                    && name.GetString() == type && detail.TryGetProperty(property, out var value))
                    return value.Clone();
        }
        catch (JsonException) { }
        return null;
    }
}
