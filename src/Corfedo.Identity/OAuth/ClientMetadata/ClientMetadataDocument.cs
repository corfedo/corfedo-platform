using System.Security.Cryptography;
using System.Text.Json;
using Corfedo.Contracts.Identity;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Corfedo.Identity.OAuth.ClientMetadata;

/// <summary>A validated Client ID Metadata Document of a public client.</summary>
public sealed record ClientMetadataDocument
{
    public const int MaximumRedirectUris = 8;
    /// <summary>The reason given for a document whose <c>client_id</c> is not its URL.</summary>
    public const string ClientIdMismatch = "client_id does not equal the document URL";

    public required string ClientId { get; init; }
    public required string ClientName { get; init; }
    public required IReadOnlyList<string> RedirectUris { get; init; }
    public required bool RefreshToken { get; init; }
    public required bool DpopBound { get; init; }

    /// <summary>SHA-256 of the document bytes, hexadecimal.</summary>
    public string Hash { get; init; } = "";

    /// <summary>Parses and validates a document fetched from <paramref name="clientId"/>; null with a reason when it is invalid.</summary>
    public static ClientMetadataDocument? Parse(ReadOnlySpan<byte> json, string clientId, out string? reason)
    {
        reason = null;
        if (!ClientIdentifiers.IsClientIdUrl(clientId))
        {
            reason = "the client identifier is not a client metadata URL";
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json.ToArray());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                reason = "not a JSON object";
                return null;
            }

            string? Text(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            // Absent: null. Present but not an array of strings: empty, which every rule below rejects.
            string[]? Texts(string name) => !root.TryGetProperty(name, out var value) ? null
                : value.ValueKind == JsonValueKind.Array && value.EnumerateArray().All(x => x.ValueKind == JsonValueKind.String)
                    ? value.EnumerateArray().Select(x => x.GetString()!).ToArray() : [];
            var grants = Texts("grant_types") ?? [GrantTypes.AuthorizationCode];
            var hasDpop = root.TryGetProperty("dpop_bound_access_tokens", out var dpop);
            if (Text("client_id") != clientId) reason = ClientIdMismatch;
            else if (Text("client_name") is not { Length: >= 1 and <= 200 }) reason = "client_name is required";
            else if (root.TryGetProperty("client_secret", out _) || root.TryGetProperty("client_secret_expires_at", out _)) reason = "documents cannot carry secrets";
            else if (AuthenticationReason(root, Texts("token_endpoint_auth_methods_supported")) is { } invalid) reason = invalid;
            else if (root.TryGetProperty("jwks", out _) && root.TryGetProperty("jwks_uri", out _)) reason = "jwks and jwks_uri cannot both be present";
            else if (Texts("redirect_uris") is not { Length: >= 1 and <= MaximumRedirectUris } redirects || !redirects.All(IsRedirectUri))
                reason = "redirect_uris are missing or not allowed";
            else if (!grants.Contains(GrantTypes.AuthorizationCode)) reason = "the authorization_code grant is required";
            else if (!(Texts("response_types") ?? [ResponseTypes.Code]).Contains(ResponseTypes.Code)) reason = "the code response type is required";
            else if (hasDpop && dpop.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) reason = "dpop_bound_access_tokens must be a boolean";
            else return new()
            {
                ClientId = clientId, ClientName = Text("client_name")!, RedirectUris = redirects, RefreshToken = grants.Contains(GrantTypes.RefreshToken),
                DpopBound = hasDpop && dpop.ValueKind == JsonValueKind.True, Hash = Convert.ToHexString(SHA256.HashData(json))
            };
            return null;
        }
        catch (JsonException)
        {
            reason = "not valid JSON";
            return null;
        }
    }

    // The client is public: it declares none among its methods. The plural property takes precedence and must contain the singular one
    // when both are present; without either the method is none, never RFC 7591's client_secret_basic default. No declared method may use
    // a shared secret.
    private static string? AuthenticationReason(JsonElement root, string[]? methods)
    {
        var hasMethod = root.TryGetProperty("token_endpoint_auth_method", out var single);
        if (hasMethod && single.ValueKind != JsonValueKind.String) return "token_endpoint_auth_method must be a string";
        if (methods is { Length: 0 }) return "token_endpoint_auth_methods_supported must be a non-empty array of strings";
        var method = hasMethod ? single.GetString()! : null;
        string[] declared = [.. methods ?? [], .. method is null ? [] : new[] { method }];
        if (declared.Any(x => x.StartsWith("client_secret_", StringComparison.Ordinal))) return "documents cannot use shared-secret authentication";
        if (methods is not null && method is not null && !methods.Contains(method))
            return "token_endpoint_auth_method is not in token_endpoint_auth_methods_supported";
        return (methods ?? [method ?? ClientAuthenticationMethods.None]).Contains(ClientAuthenticationMethods.None) ? null
            : "the document declares no supported token endpoint authentication method";
    }

    // Exact URIs without wildcards: HTTPS, HTTP on a loopback host (any port at request time) or a private-use
    // scheme containing a dot.
    private static bool IsRedirectUri(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Fragment.Length == 0 && uri.UserInfo.Length == 0 && !value.Contains('*')
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.Host is "localhost" or "127.0.0.1" or "[::1]"
            || uri.Scheme.Contains('.'));
}
