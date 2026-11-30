using System.Security.Claims;
using System.Text.Json;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;

namespace Corfedo.Identity.OAuth.Issuer;

internal static class DpopBinding
{
    public static bool TryRead(ClaimsPrincipal principal, out string? jkt)
    {
        jkt = null;
        var claims = principal.FindAll(OpenIddictConstants.Claims.Confirmation).ToArray();
        if (claims.Length == 0) return true;
        if (claims.Length != 1) return false;
        try
        {
            using var json = JsonDocument.Parse(claims[0].Value);
            var value = json.RootElement;
            if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Count() != 1
                || !value.TryGetProperty("jkt", out var thumbprint) || thumbprint.ValueKind != JsonValueKind.String
                || thumbprint.GetString() is not { Length: 43 } text) return false;
            var bytes = Base64UrlEncoder.DecodeBytes(text);
            if (bytes.Length != 32 || Base64UrlEncoder.Encode(bytes) != text) return false;
            jkt = text;
            return true;
        }
        catch (Exception error) when (error is JsonException or FormatException or ArgumentException)
        {
            return false;
        }
    }

    public static void Set(ClaimsPrincipal principal, string jkt) =>
        principal.SetClaim(OpenIddictConstants.Claims.Confirmation, JsonSerializer.SerializeToElement(new { jkt }));
}
