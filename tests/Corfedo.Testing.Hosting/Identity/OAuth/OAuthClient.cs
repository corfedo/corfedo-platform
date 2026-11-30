using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Corfedo.Testing.Hosting.Identity.OAuth;

public sealed record TokenResult(HttpStatusCode Status, string? AccessToken, string? RefreshToken, string? Error)
{
    public bool Succeeded => Error is null && AccessToken is not null;
    public string? TokenType { get; init; }
}

public sealed record AuthorizationStart(string Verifier, string State, string Url, HttpResponseMessage Page, string Html);

/// <summary>Drives the public HTTP protocol the way a native client and its system browser do.</summary>
public static partial class OAuthClient
{
    public const string Redirect = "http://localhost:50123/callback";

    public static async Task<AuthorizationStart> BeginAsync(HttpClient browser, string clientId = OAuthWorld.DefaultClientId, string? resource = null, string scope = "corfedo:repositories:code:read offline_access",
        string? verifier = null, string? redirect = null, string method = "S256", string? state = null, string? prompt = null)
    {
        verifier ??= Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        var challenge = method == "S256" ? Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))) : verifier;
        state ??= Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(12));
        var query = new Dictionary<string, string?>
        {
            ["client_id"] = clientId, ["response_type"] = "code", ["redirect_uri"] = redirect ?? Redirect, ["scope"] = scope,
            ["resource"] = resource ?? OAuthWorld.ApiUri.AbsoluteUri, ["state"] = state, ["code_challenge"] = challenge, ["code_challenge_method"] = method
        };
        if (prompt is not null) query["prompt"] = prompt;
        var (url, page) = await RequestAsync(browser, QueryHelpers.AddQueryString("/oauth/authorize", query));
        return new(verifier, state, url, page, await page.Content.ReadAsStringAsync());
    }

    /// <summary>Requests an authorization address and follows the issuer's redirect to the cached request (<c>request_uri</c>), as a
    /// browser does; returns the address the page was served at.</summary>
    public static async Task<(string Url, HttpResponseMessage Page)> RequestAsync(HttpClient browser, string url)
    {
        var page = await browser.GetAsync(url);
        if (page.StatusCode != HttpStatusCode.Redirect || page.Headers.Location is not { } location) return (url, page);
        var target = location.IsAbsoluteUri ? location.PathAndQuery : location.OriginalString;
        if (!target.StartsWith("/oauth/authorize?", StringComparison.Ordinal) || !target.Contains("request_uri=", StringComparison.Ordinal)) return (url, page);
        page.Dispose();
        return (target, await browser.GetAsync(target));
    }

    /// <summary>Submits the rendered form for the host's workspace with its checked capabilities, or <paramref name="capabilities"/>;
    /// returns the authorization response.</summary>
    public static async Task<HttpResponseMessage> SubmitAsync(HttpClient browser, AuthorizationStart start, string decision = "allow",
        string? interaction = null, Action<Dictionary<string, string>>? change = null, IReadOnlyList<string>? capabilities = null)
    {
        var fields = HiddenFields(start.Html);
        if (interaction is not null) fields["Interaction"] = interaction;
        fields["Decision"] = decision;
        fields["RepositoryMode"] = Regex.Match(start.Html, "name=\"RepositoryMode\" value=\"(All|Only)\" checked").Groups[1].Value;
        change?.Invoke(fields);
        capabilities ??= CheckedCapabilities(start.Html);
        return await browser.PostAsync(start.Url.Split('?')[0],
            new FormUrlEncodedContent(fields.Concat(capabilities.Select(x => KeyValuePair.Create("Capabilities", x)))));
    }

    /// <summary>The capabilities whose boxes the rendered consent form has checked.</summary>
    public static IReadOnlyList<string> CheckedCapabilities(string html) =>
        Regex.Matches(html, "name=\"Capabilities\" value=\"([^\"]+)\" checked").Select(x => WebUtility.HtmlDecode(x.Groups[1].Value)).ToArray();

    /// <summary>The token endpoint on the client's workspace host.</summary>
    public static Uri TokenEndpoint(HttpClient client) => new($"https://{client.DefaultRequestHeaders.Host ?? OAuthWorld.IssuerUri.Host}/oauth/token");

    /// <summary>The workspace host that issued an access token, where it is used.</summary>
    public static string Host(string accessToken) => new Uri(new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(accessToken).Issuer).Host;

    public static string? Code(HttpResponseMessage response) => Parameter(response, "code");
    public static string? Parameter(HttpResponseMessage response, string name) =>
        response.Headers.Location is { } location ? QueryHelpers.ParseQuery(location.Query).GetValueOrDefault(name).ToString() is { Length: > 0 } value ? value : null : null;

    public static Dictionary<string, string> HiddenFields(string html)
    {
        var fields = new Dictionary<string, string>();
        foreach (Match match in HiddenInput().Matches(html)) fields[WebUtility.HtmlDecode(match.Groups[1].Value)] = WebUtility.HtmlDecode(match.Groups[2].Value);
        var token = AntiforgeryInput().Match(html);
        if (token.Success) fields["__RequestVerificationToken"] = WebUtility.HtmlDecode(token.Groups[1].Value);
        return fields;
    }

    private static Dictionary<string, string> Form(params (string Name, string? Value)[] fields) =>
        fields.Where(x => x.Value is not null).ToDictionary(x => x.Name, x => x.Value!);

    public static Task<TokenResult> ExchangeAsync(HttpClient client, string code, string verifier, string clientId = OAuthWorld.DefaultClientId, string? redirect = null, string? resource = null,
        DpopKey? proofKey = null) =>
        TokenAsync(client, Form(("grant_type", "authorization_code"), ("code", code), ("code_verifier", verifier), ("client_id", clientId),
            ("redirect_uri", redirect ?? Redirect), ("resource", resource)), proofs: proofKey is null ? null : [proofKey.Proof(endpoint: TokenEndpoint(client))]);

    public static Task<TokenResult> RefreshAsync(HttpClient client, string refreshToken, string clientId = OAuthWorld.DefaultClientId, string? scope = null, DpopKey? proofKey = null) =>
        TokenAsync(client, Form(("grant_type", "refresh_token"), ("refresh_token", refreshToken), ("client_id", clientId), ("scope", scope)),
            proofs: proofKey is null ? null : [proofKey.Proof(endpoint: TokenEndpoint(client))]);

    public static Task<TokenResult> AssertionAsync(HttpClient client, string clientId, string assertion, string? scope = null, string? resource = null,
        DpopKey? proofKey = null) =>
        TokenAsync(client, Form(("grant_type", "client_credentials"), ("client_id", clientId),
            ("client_assertion_type", "urn:ietf:params:oauth:client-assertion-type:jwt-bearer"), ("client_assertion", assertion), ("scope", scope), ("resource", resource)),
            proofs: proofKey is null ? null : [proofKey.Proof(endpoint: TokenEndpoint(client))]);

    public static async Task<TokenResult> TokenAsync(HttpClient client, Dictionary<string, string> form, CancellationToken cancellation = default,
        IReadOnlyList<string>? proofs = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/oauth/token") { Content = new FormUrlEncodedContent(form) };
        if (proofs is not null) request.Headers.TryAddWithoutValidation("DPoP", proofs);
        using var response = await client.SendAsync(request, cancellation);
        var body = await response.Content.ReadAsStringAsync(cancellation);
        // An unhandled failure answers with an empty body in Production; any other body is parsed, so a developer exception page or a text failure
        // fails the caller instead of reading as a token error.
        if (body.Length == 0) return new(response.StatusCode, null, null, response.IsSuccessStatusCode ? null : "empty_response");
        using var json = JsonDocument.Parse(body);
        string? Read(string name) => json.RootElement.TryGetProperty(name, out var value) ? value.GetString() : null;
        return new(response.StatusCode, Read("access_token"), Read("refresh_token"), Read("error")) { TokenType = Read("token_type") };
    }

    /// <summary>A private_key_jwt assertion whose audience is the issuer URI.</summary>
    public static string Assertion(SecurityKey key, string algorithm, string clientId, string? jti = null, string? audience = null, TimeSpan? lifetime = null,
        TimeSpan? issuedOffset = null, bool omitJti = false)
    {
        var now = DateTimeOffset.UtcNow + (issuedOffset ?? TimeSpan.Zero);
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = clientId, Audience = audience ?? OAuthWorld.IssuerUri.AbsoluteUri, IssuedAt = now.UtcDateTime, NotBefore = now.UtcDateTime.AddSeconds(-1), TokenType = "client-authentication+jwt",
            Expires = (now + (lifetime ?? TimeSpan.FromSeconds(30))).UtcDateTime, SigningCredentials = new SigningCredentials(key, algorithm),
            Claims = new Dictionary<string, object> { ["sub"] = clientId }
        };
        if (!omitJti) descriptor.Claims["jti"] = jti ?? Guid.NewGuid().ToString("N");
        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    [GeneratedRegex("<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\"")] private static partial Regex HiddenInput();
    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")] private static partial Regex AntiforgeryInput();
}
