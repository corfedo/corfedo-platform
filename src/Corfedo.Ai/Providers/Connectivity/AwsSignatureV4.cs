using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Corfedo.Ai.Providers.Connectivity;

/// <summary>A request to sign: the method, the path and query as sent, the headers to sign, and the hex SHA-256 of the body.</summary>
public sealed record AwsSignedRequest
{
    public required string Method { get; init; }
    public required string Path { get; init; }
    public string Query { get; init; } = "";
    public required IReadOnlyList<KeyValuePair<string, string>> Headers { get; init; }
    public required string PayloadHash { get; init; }
}

/// <summary>
/// The parts of a signature: the canonical request, the string to sign, the signature, and the <c>x-amz-date</c> and <c>Authorization</c>
/// header values.
/// </summary>
public sealed record AwsSignature
{
    public required string CanonicalRequest { get; init; }
    public required string StringToSign { get; init; }
    public required string Signature { get; init; }
    public required string Timestamp { get; init; }
    public required string Authorization { get; init; }
}

/// <summary>
/// AWS Signature Version 4 in the <c>Authorization</c> header, for services other than Amazon S3: the path is normalized and its sent form
/// URI-encoded again, query parameters are decoded, re-encoded and sorted, and the given headers plus <c>x-amz-date</c> are signed.
/// </summary>
public static class AwsSignatureV4
{
    public const string Algorithm = "AWS4-HMAC-SHA256", DateHeader = "x-amz-date";
    public static readonly string EmptyPayloadHash = Hash([]);

    public static AwsSignature Sign(AwsSignedRequest request, string accessKeyId, string secretAccessKey, string region, string service, DateTimeOffset time)
    {
        var timestamp = time.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var date = timestamp[..8];
        var headers = request.Headers.Append(new(DateHeader, timestamp))
            .GroupBy(x => x.Key.ToLowerInvariant(), x => Trim(x.Value), StringComparer.Ordinal)
            .OrderBy(x => x.Key, StringComparer.Ordinal).ToArray();
        var signedHeaders = string.Join(';', headers.Select(x => x.Key));
        var canonical = string.Join('\n', request.Method, CanonicalPath(request.Path), CanonicalQuery(request.Query),
            string.Concat(headers.Select(x => $"{x.Key}:{string.Join(',', x)}\n")), signedHeaders, request.PayloadHash);
        var scope = $"{date}/{region}/{service}/aws4_request";
        var stringToSign = $"{Algorithm}\n{timestamp}\n{scope}\n{Hash(Encoding.UTF8.GetBytes(canonical))}";
        var key = Hmac(Encoding.UTF8.GetBytes("AWS4" + secretAccessKey), date);
        key = Hmac(Hmac(Hmac(key, region), service), "aws4_request");
        var signature = Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(stringToSign)));
        return new()
        {
            CanonicalRequest = canonical, StringToSign = stringToSign, Signature = signature, Timestamp = timestamp,
            Authorization = $"{Algorithm} Credential={accessKeyId}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}",
        };
    }

    public static string Hash(ReadOnlySpan<byte> payload) => Convert.ToHexStringLower(SHA256.HashData(payload));

    private static byte[] Hmac(byte[] key, string value) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value));

    // Leading and trailing spaces are removed and runs of whitespace, including folded lines, become one space.
    private static string Trim(string value) => string.Join(' ', value.Split((char[])[' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));

    // Dot segments are removed and empty segments collapsed, keeping a trailing slash; then every byte but unreserved characters and '/' is
    // percent-encoded, so an already encoded path is encoded twice.
    private static string CanonicalPath(string path)
    {
        var segments = new List<string>();
        foreach (var segment in path.Split('/'))
        {
            if (segment is "" or ".") continue;
            if (segment == "..") { if (segments.Count > 0) segments.RemoveAt(segments.Count - 1); continue; }
            segments.Add(Encode(segment));
        }
        var trailing = segments.Count > 0 && (path.EndsWith('/') || path.EndsWith("/.", StringComparison.Ordinal));
        return "/" + string.Join('/', segments) + (trailing ? "/" : "");
    }

    private static string CanonicalQuery(string query) => string.Join('&', query.Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(parameter => parameter.Split('=', 2))
        .Select(pair => (Name: Encode(Uri.UnescapeDataString(pair[0])), Value: Encode(Uri.UnescapeDataString(pair.Length == 2 ? pair[1] : ""))))
        .OrderBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Value, StringComparer.Ordinal)
        .Select(x => $"{x.Name}={x.Value}"));

    private static string Encode(string value)
    {
        var encoded = new StringBuilder(value.Length);
        foreach (var b in Encoding.UTF8.GetBytes(value))
            if (b is (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'a' and <= (byte)'z') or (>= (byte)'0' and <= (byte)'9') or (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~')
                encoded.Append((char)b);
            else encoded.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        return encoded.ToString();
    }
}
