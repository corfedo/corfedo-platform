using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Corfedo.Features.Integrations.Slack.Client;

/// <summary>
/// Slack's request signature (https://docs.slack.dev/authentication/verifying-requests-from-slack): <c>v0=</c> and the hex HMAC-SHA256 of
/// <c>v0:{timestamp}:{raw body}</c> keyed with the app's signing secret. A request is accepted only when its timestamp is within
/// <see cref="MaximumSkew"/> of the current time and the signature matches in a constant-time comparison.
/// </summary>
public static class SlackRequestSignature
{
    public const string TimestampHeader = "X-Slack-Request-Timestamp", SignatureHeader = "X-Slack-Signature";
    public static readonly TimeSpan MaximumSkew = TimeSpan.FromMinutes(5);

    public static bool Verify(ReadOnlySpan<byte> signingSecret, string? timestamp, string? signature, ReadOnlySpan<byte> body, DateTimeOffset now)
    {
        if (timestamp is not { Length: > 0 and <= 12 } || !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            || Math.Abs(now.ToUnixTimeSeconds() - seconds) > MaximumSkew.TotalSeconds)
            return false;
        Span<byte> given = stackalloc byte[32];
        if (signature is not { Length: 67 } || !signature.StartsWith("v0=", StringComparison.Ordinal)
            || Convert.FromHexString(signature.AsSpan(3), given, out _, out var written) != OperationStatus.Done || written != given.Length)
            return false;
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, signingSecret);
        hmac.AppendData(Encoding.ASCII.GetBytes($"v0:{timestamp}:"));
        hmac.AppendData(body);
        Span<byte> expected = stackalloc byte[32];
        hmac.GetHashAndReset(expected);
        return CryptographicOperations.FixedTimeEquals(expected, given);
    }
}
