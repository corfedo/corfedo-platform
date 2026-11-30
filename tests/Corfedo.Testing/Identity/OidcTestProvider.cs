using Corfedo.Testing.Transport;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Corfedo.Testing.Identity;


public enum OidcFault { None, WrongNonce, WrongIssuer, WrongAudience, Expired, WrongMetadata }

/// <summary>
/// A code/PKCE OIDC provider with signed ID tokens over HTTPS on loopback, which a deployment with the <c>AllowPrivateNetwork</c> issuer egress
/// mode calls with its own client. It redirects only to the callback URIs registered with <see cref="AddRedirect"/>. The person signing in is
/// <see cref="Subject"/> and the
/// evidence properties, or what the authorization request names in the test-only <c>subject</c>, <c>auth_time</c> and <c>acr</c> parameters,
/// as a person choosing an account on the provider's page would.
/// </summary>
public sealed class OidcTestProvider : IAsyncDisposable
{
    private readonly RSA _rsa = TestKeys.CreateRsa();
    private readonly CryptoProviderFactory _crypto = new();
    private readonly ConcurrentDictionary<string, AuthorizationCode> _codes = new();
    private readonly ConcurrentDictionary<string, bool> _redirects = new();
    private WebApplication? _http;
    private X509Certificate2? _certificate;
    private Uri _address = null!;
    public string ClientId { get; } = "corfedo-web";
    public string ClientSecret { get; set; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public string Issuer => _address.ToString().TrimEnd('/');
    public string Subject { get; set; } = "provider-subject";
    public OidcFault Fault { get; set; }
    // Authentication evidence the provider asserts in ID tokens; absent unless set.
    public DateTimeOffset? AuthTime { get; set; }
    public string? Acr { get; set; }
    public string[] Amr { get; set; } = [];
    /// <summary>Further ID token claims, such as a groups claim.</summary>
    public Dictionary<string, object> Claims { get; } = [];
    public string? LastMaxAge { get; private set; }
    public int RedeemedCodes { get; private set; }

    /// <summary>Registers a callback URI that authorization requests may redirect to.</summary>
    public void AddRedirect(Uri callback) => _redirects.TryAdd(callback.AbsoluteUri, true);

    /// <summary>
    /// A provider on a free loopback port serving <paramref name="certificate"/>, which covers <c>localhost</c>, the host of its issuer. The provider
    /// disposes the certificate.
    /// </summary>
    public static async Task<OidcTestProvider> StartAsync(X509Certificate2 certificate)
    {
        var provider = new OidcTestProvider { _certificate = certificate };
        try
        {
            var builder = WebApplication.CreateBuilder([]);
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
            provider._http = builder.Build();
            provider.Map(provider._http);
            await provider._http.StartAsync();
            var bound = new Uri(provider._http.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            provider._address = new UriBuilder(Uri.UriSchemeHttps, "localhost", bound.Port).Uri;
            return provider;
        }
        catch { await provider.DisposeAsync(); throw; }
    }

    private void Map(WebApplication app)
    {
        app.MapGet("/.well-known/openid-configuration", () => Results.Json(new
        {
            issuer = Fault == OidcFault.WrongMetadata ? "https://untrusted.test" : Issuer, authorization_endpoint = Issuer + "/authorize",
            token_endpoint = Issuer + "/token", jwks_uri = Issuer + "/keys",
            response_types_supported = new[] { "code" }, response_modes_supported = new[] { "query", "form_post" },
            subject_types_supported = new[] { "public" }, id_token_signing_alg_values_supported = new[] { "RS256" },
            code_challenge_methods_supported = new[] { "S256" }, token_endpoint_auth_methods_supported = new[] { "client_secret_post" }
        }));
        app.MapGet("/keys", () =>
        {
            var key = _rsa.ExportParameters(false);
            return Results.Json(new { keys = new[] { new { kty = "RSA", use = "sig", kid = "test", alg = "RS256",
                n = Base64UrlEncoder.Encode(key.Modulus!), e = Base64UrlEncoder.Encode(key.Exponent!) } } });
        });
        app.MapGet("/authorize", Authorize);
        app.MapPost("/token", TokenAsync);
    }

    private IResult Authorize(HttpRequest request)
    {
        var query = request.Query;
        LastMaxAge = query["max_age"].FirstOrDefault();
        var redirect = query["redirect_uri"].ToString();
        if (!_redirects.ContainsKey(redirect) || query["client_id"] != ClientId || query["response_type"] != "code"
            || query["code_challenge_method"] != "S256" || string.IsNullOrEmpty(query["nonce"]) || string.IsNullOrEmpty(query["code_challenge"]))
            return Results.BadRequest();
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var authTime = query["auth_time"].FirstOrDefault() is { } named ? DateTimeOffset.FromUnixTimeSeconds(long.Parse(named, System.Globalization.CultureInfo.InvariantCulture)) : AuthTime;
        _codes[code] = new() { Subject = query["subject"].FirstOrDefault() ?? Subject, Redirect = redirect, Nonce = query["nonce"].ToString(),
            Challenge = query["code_challenge"].ToString(), AuthTime = authTime, Acr = query["acr"].FirstOrDefault() ?? Acr };
        if (query["response_mode"] == "form_post")
            return Results.Content(new XElement("form", new XAttribute("method", "post"), new XAttribute("action", redirect),
                new XElement("input", new XAttribute("type", "hidden"), new XAttribute("name", "code"), new XAttribute("value", code)),
                new XElement("input", new XAttribute("type", "hidden"), new XAttribute("name", "state"), new XAttribute("value", query["state"].ToString())))
                .ToString(SaveOptions.DisableFormatting), "text/html");
        return Results.Redirect(QueryHelpers.AddQueryString(redirect, new Dictionary<string, string?> { ["code"] = code, ["state"] = query["state"].ToString() }));
    }

    private async Task<IResult> TokenAsync(HttpRequest request)
    {
        var form = await request.ReadFormAsync(request.HttpContext.RequestAborted);
        if (form["grant_type"] != "authorization_code" || form["client_id"] != ClientId || form["client_secret"] != ClientSecret
            || !_codes.TryRemove(form["code"].ToString(), out var code) || code.Redirect != form["redirect_uri"]
            || code.Challenge != Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString()))))
            return Results.BadRequest(new { error = "invalid_grant" });
        RedeemedCodes++;
        var now = DateTime.UtcNow;
        var claims = new Dictionary<string, object> { ["sub"] = code.Subject, ["name"] = "OIDC User", ["email"] = "user@example.test",
            ["nonce"] = Fault == OidcFault.WrongNonce ? "wrong-nonce" : code.Nonce };
        if (code.AuthTime is { } authenticated) claims["auth_time"] = authenticated.ToUnixTimeSeconds();
        if (code.Acr is not null) claims["acr"] = code.Acr;
        if (Amr.Length > 0) claims["amr"] = Amr;
        foreach (var (name, value) in Claims) claims[name] = value;
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Fault == OidcFault.WrongIssuer ? "https://untrusted.test" : Issuer,
            Audience = Fault == OidcFault.WrongAudience ? "another-client" : ClientId,
            IssuedAt = now.AddMinutes(-10), NotBefore = now.AddMinutes(-10), Expires = Fault == OidcFault.Expired ? now.AddMinutes(-5) : now.AddMinutes(5),
            Claims = claims,
            SigningCredentials = new(new RsaSecurityKey(_rsa) { KeyId = "test", CryptoProviderFactory = _crypto }, SecurityAlgorithms.RsaSha256)
        });
        return Results.Json(new { id_token = token, access_token = "test-access-token", token_type = "Bearer", expires_in = 300 });
    }

    public async ValueTask DisposeAsync()
    {
        if (_http is not null) { await _http.StopAsync(); await _http.DisposeAsync(); }
        ((IDisposable)_crypto.CryptoProviderCache).Dispose();
        _rsa.Dispose();
        _certificate?.Dispose();
    }
    private sealed record AuthorizationCode
    {
        public required string Subject { get; init; }
        public required string Redirect { get; init; }
        public required string Nonce { get; init; }
        public required string Challenge { get; init; }
        public DateTimeOffset? AuthTime { get; init; }
        public string? Acr { get; init; }
    }
}
