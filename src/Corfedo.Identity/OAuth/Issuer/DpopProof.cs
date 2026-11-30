using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Corfedo.Identity.OAuth.Issuer;

/// <summary>Validates a proof against a configured endpoint URI and the request's method and access token.</summary>
internal static class DpopProof
{
    internal sealed record Validated
    {
        public required string Jkt { get; init; }
        public required string Jti { get; init; }
        public required DateTimeOffset IssuedAt { get; init; }
    }

    public static async ValueTask<Validated?> ValidateAsync(IReadOnlyList<string> headers, string method, Uri endpoint,
        string? accessToken, DateTimeOffset now, DpopLimits limits)
    {
        if (headers.Count != 1 || headers[0] is not { Length: > 0 and <= 4096 } compact) return null;
        var parts = compact.Split('.');
        if (parts.Length != 3 || parts.Any(x => x.Length == 0 || x.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))) return null;
        try
        {
            using var header = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(parts[0]));
            using var payload = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(parts[1]));
            if (!UniqueObject(header.RootElement) || !UniqueObject(payload.RootElement)) return null;
            var h = header.RootElement;
            var p = payload.RootElement;
            if (Text(h, "typ") != "dpop+jwt" || Text(h, "alg") != "ES256"
                || !h.TryGetProperty("jwk", out var jwk) || !UniqueObject(jwk)
                || Text(jwk, "kty") != "EC" || Text(jwk, "crv") != "P-256" || jwk.TryGetProperty("d", out _)) return null;
            var x = Coordinate(Text(jwk, "x"));
            var y = Coordinate(Text(jwk, "y"));
            if (x is null || y is null || Text(p, "jti") is not { Length: > 0 and <= 128 } jti || Text(p, "htm") != method
                || Text(p, "htu") is not { } htu || !Uri.TryCreate(htu, UriKind.Absolute, out var uri)
                || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0
                || !string.Equals(Normalize(uri), Normalize(endpoint), StringComparison.Ordinal)
                || !p.TryGetProperty("iat", out var iat) || !iat.TryGetDouble(out var seconds)) return null;
            var issued = DateTimeOffset.UnixEpoch.AddSeconds(seconds);
            if (issued < now - limits.ProofMaximumAge || issued > now + limits.ProofMaximumFutureSkew) return null;
            if (accessToken is null ? p.TryGetProperty("ath", out _) : Text(p, "ath") != AccessTokenHash(accessToken)) return null;
            using var ec = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new() { X = x, Y = y } });
            var key = new ECDsaSecurityKey(ec) { CryptoProviderFactory = new() { CacheSignatureProviders = false } };
            var result = await new JsonWebTokenHandler { MapInboundClaims = false }.ValidateTokenAsync(compact, new TokenValidationParameters
            {
                RequireSignedTokens = true, IssuerSigningKey = key, ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
                ValidateIssuer = false, ValidateAudience = false, ValidateLifetime = false, RequireExpirationTime = false,
                ValidTypes = ["dpop+jwt"]
            });
            if (!result.IsValid) return null;
            var publicKey = new JsonWebKey { Kty = "EC", Crv = "P-256", X = Base64UrlEncoder.Encode(x), Y = Base64UrlEncoder.Encode(y) };
            return new() { Jkt = Base64UrlEncoder.Encode(publicKey.ComputeJwkThumbprint()), Jti = jti, IssuedAt = issued };
        }
        catch (Exception error) when (error is JsonException or FormatException or ArgumentException or CryptographicException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static string AccessTokenHash(string token) => Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(token)));

    private static string Normalize(Uri uri) => uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool UniqueObject(JsonElement element) => element.ValueKind == JsonValueKind.Object
        && element.EnumerateObject().Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() == element.EnumerateObject().Count();
    private static byte[]? Coordinate(string? value)
    {
        if (value is null || value.Length != 43) return null;
        var bytes = Base64UrlEncoder.DecodeBytes(value);
        return bytes.Length == 32 && Base64UrlEncoder.Encode(bytes) == value ? bytes : null;
    }
}
