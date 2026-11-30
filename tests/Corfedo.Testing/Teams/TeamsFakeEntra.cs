using System.Buffers.Text;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace Corfedo.Testing.Teams;

public sealed partial class TeamsFake
{
    /// <summary>The audience of app tokens for the Bot Connector, and the scope that requests them with <c>/.default</c>.</summary>
    public const string BotFrameworkAudience = "https://api.botframework.com";
    /// <summary>The tenant behind the legacy multi-tenant token endpoint, whose tokens the Bot Connector refuses for tenant apps.</summary>
    public const string BotFrameworkTenant = "botframework.com";
    private const string BotFrameworkTenantId = "d6d49420-f39b-4df7-a1dc-d59a935871db";
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(1), CodeLifetime = TimeSpan.FromMinutes(10);

    private readonly RSA _botFrameworkKey = RSA.Create(2048), _unendorsedKey = RSA.Create(2048), _unknownKey = RSA.Create(2048), _entraKey = RSA.Create(2048);
    private readonly Dictionary<string, TeamsBot> _bots = [];
    private readonly Dictionary<string, AuthorizationCode> _codes = [];
    private TeamsUser? _browserUser;

    private sealed record AuthorizationCode(string ClientId, string RedirectUri, string? Challenge, string? Nonce, TeamsUser User, DateTimeOffset ExpiresAt)
    {
        public bool Used { get; set; }
    }

    /// <summary>Registers a bot's Entra application in its home tenant, which has consented to it.</summary>
    public TeamsBot RegisterBot(string homeTenantId, string name = "Corfedo", string? appId = null)
    {
        var bot = new TeamsBot { AppId = appId ?? Guid.NewGuid().ToString(), HomeTenantId = homeTenantId, Name = name };
        bot.ConsentedTenants.Add(homeTenantId);
        lock (_gate) _bots[bot.AppId] = bot;
        return bot;
    }

    public void AddSecret(TeamsBot bot, string secret) { lock (_gate) bot.Secrets.Add(secret); }
    public void RemoveSecret(TeamsBot bot, string secret) { lock (_gate) bot.Secrets.Remove(secret); }
    /// <summary>Adds a certificate credential; only its public key is used.</summary>
    public void AddCertificate(TeamsBot bot, X509Certificate2 certificate) { lock (_gate) bot.Certificates.Add(certificate); }
    /// <summary>Creates the bot's service principal in <paramref name="tenantId"/>, as admin consent does.</summary>
    public void GrantConsent(TeamsBot bot, string tenantId) { lock (_gate) bot.ConsentedTenants.Add(tenantId); }
    public bool HasConsent(TeamsBot bot, string tenantId) { lock (_gate) return bot.ConsentedTenants.Contains(tenantId); }

    /// <summary>The user the browser is signed in as for the authorize and admin consent endpoints; null signs out.</summary>
    public void SignInBrowser(TeamsUser? user) { lock (_gate) _browserUser = user; }

    private (string Operation, Func<HttpContext, TeamsApiCall, string[], IResult>? Handle) EntraRoute(string method, string[] s) => s switch
    {
        [_, "oauth2", "v2.0", "token"] when method == "POST" => (TeamsOperations.Token, (_, call, segments) => Token(call, segments[0])),
        [_, "oauth2", "v2.0", "authorize"] => (TeamsOperations.Authorize, (context, _, segments) => Authorize(context, segments[0])),
        [_, "v2.0", "adminconsent"] => (TeamsOperations.AdminConsent, (context, _, segments) => AdminConsent(context, segments[0])),
        [_, "v2.0", ".well-known", "openid-configuration"] => (TeamsOperations.Metadata, (_, _, segments) => EntraMetadata(segments[0])),
        [_, "discovery", "v2.0", "keys"] => (TeamsOperations.Metadata, (_, _, _) => Json(Keys((_entraKey, "entra", null)))),
        ["common", "discovery", "instance"] => (TeamsOperations.Metadata, (context, _, _) => InstanceDiscovery(context)),
        _ => ("unknown", null)
    };

    private IResult Token(TeamsApiCall call, string tenant)
    {
        var form = QueryHelpers.ParseQuery(call.Body);
        string? Field(string name) => form.TryGetValue(name, out var values) ? values.FirstOrDefault() : null;
        var clientId = Field("client_id");
        TeamsBot? bot;
        lock (_gate) bot = clientId is null ? null : _bots.GetValueOrDefault(clientId);
        if (bot is null)
            return EntraError(400, "unauthorized_client", 700016, $"Application with identifier '{clientId}' was not found in the directory '{tenant}'.");
        if (Authenticate(bot, tenant, Field("client_secret"), Field("client_assertion_type"), Field("client_assertion")) is { } refused) return refused;
        return Field("grant_type") switch
        {
            "client_credentials" => ClientCredentials(bot, tenant, Field("scope")),
            "authorization_code" => CodeExchange(bot, Field("code"), Field("redirect_uri"), Field("code_verifier"), Field("client_info") == "1"),
            var grant => EntraError(400, "unsupported_grant_type", 70003, $"The app requested an unsupported grant type '{grant}'.")
        };
    }

    /// <summary>A client secret, or a client assertion signed with a registered certificate (RS256 or PS256, <c>x5t</c> or <c>x5t#S256</c>).</summary>
    private IResult? Authenticate(TeamsBot bot, string tenant, string? secret, string? assertionType, string? assertion)
    {
        if (secret is not null)
        {
            lock (_gate)
                return bot.Secrets.Contains(secret) ? null
                    : EntraError(401, "invalid_client", 7000215, "Invalid client secret provided. Ensure the secret being sent in the request is the client secret value, not the client secret ID.");
        }
        if (assertionType != "urn:ietf:params:oauth:client-assertion-type:jwt-bearer" || assertion is null)
            return EntraError(401, "invalid_client", 7000218, "The request body must contain the following parameter: 'client_assertion' or 'client_secret'.");
        if (!TryReadJwt(assertion, out var header, out var payload, out var signed, out var signature))
            return EntraError(401, "invalid_client", 50027, "JWT token is invalid or malformed.");
        X509Certificate2[] certificates;
        lock (_gate) certificates = [.. bot.Certificates];
        var x5t = Text(header, "x5t"); var x5tS256 = Text(header, "x5t#S256");
        var certificate = certificates.FirstOrDefault(c => x5t == Base64Url.EncodeToString(c.GetCertHash())
            || x5tS256 == Base64Url.EncodeToString(c.GetCertHash(HashAlgorithmName.SHA256)));
        var padding = Text(header, "alg") switch { "RS256" => RSASignaturePadding.Pkcs1, "PS256" => RSASignaturePadding.Pss, _ => null };
        using var key = certificate?.GetRSAPublicKey();
        if (key is null || padding is null || !key.VerifyData(signed, signature, HashAlgorithmName.SHA256, padding))
            return EntraError(401, "invalid_client", 700027, "The certificate with identifier used to sign the client assertion is not registered on application.");
        var now = _time.GetUtcNow().ToUnixTimeSeconds();
        var audience = Text(payload, "aud") ?? "";
        if (Text(payload, "iss") != bot.AppId || Text(payload, "sub") != bot.AppId || !audience.EndsWith($"/{tenant}/oauth2/v2.0/token", StringComparison.Ordinal)
            || NumericDate(payload["exp"]) is not { } exp || exp <= now)
            return EntraError(401, "invalid_client", 700024, "Client assertion is not within its valid time range, or its issuer, subject or audience is wrong.");
        return null;
    }

    private IResult ClientCredentials(TeamsBot bot, string tenant, string? scope)
    {
        if (scope != BotFrameworkAudience + "/.default")
            return EntraError(400, "invalid_scope", 1002012, $"The provided value for scope {scope} is not valid. Client credential flows must have a scope value with /.default suffixed to the resource identifier.");
        string tenantId;
        if (tenant == BotFrameworkTenant) tenantId = BotFrameworkTenantId;
        else if (HasConsent(bot, tenant)) tenantId = tenant;
        else return EntraError(401, "invalid_client", 7000229, $"The client application {bot.AppId} is missing service principal in the tenant {tenant}.");
        var now = _time.GetUtcNow();
        var token = SignJwt(_entraKey, "entra", new JsonObject
        {
            ["aud"] = BotFrameworkAudience, ["iss"] = $"https://sts.windows.net/{tenantId}/", ["iat"] = now.ToUnixTimeSeconds(),
            ["nbf"] = now.ToUnixTimeSeconds(), ["exp"] = (now + TokenLifetime).ToUnixTimeSeconds(), ["appid"] = bot.AppId,
            ["appidacr"] = "1", ["idtyp"] = "app", ["tid"] = tenantId, ["ver"] = "1.0"
        });
        var seconds = (int)TokenLifetime.TotalSeconds - 1;
        return Json(new JsonObject { ["token_type"] = "Bearer", ["expires_in"] = seconds, ["ext_expires_in"] = seconds, ["access_token"] = token });
    }

    private IResult Authorize(HttpContext context, string tenant)
    {
        var query = context.Request.Query;
        string? clientId = query["client_id"], redirectUri = query["redirect_uri"], challenge = query["code_challenge"];
        TeamsUser? user; bool known;
        lock (_gate) { user = _browserUser; known = clientId is not null && _bots.ContainsKey(clientId); }
        if (!known || redirectUri is null || query["response_type"] != "code")
            return Results.BadRequest("AADSTS700016: the application, redirect URI or response type is invalid.");
        if (challenge is not null && query["code_challenge_method"] != "S256")
            return Results.BadRequest("AADSTS501491: the code challenge method must be S256.");
        if (user is null || !TenantMatches(tenant, user))
            return Redirect(redirectUri, ("error", "access_denied"), ("error_description", "The user did not sign in to this tenant."), ("state", query["state"]));
        // Entra's codes are about 1,100 to 1,900 characters long (live).
        var code = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(1200));
        lock (_gate) _codes[code] = new AuthorizationCode(clientId!, redirectUri, challenge, query["nonce"], user, _time.GetUtcNow() + CodeLifetime);
        return Redirect(redirectUri, ("code", code), ("state", query["state"]), ("session_state", Guid.NewGuid().ToString()));
    }

    private IResult CodeExchange(TeamsBot bot, string? code, string? redirectUri, string? verifier, bool clientInfo)
    {
        AuthorizationCode? grant;
        lock (_gate)
        {
            grant = code is null ? null : _codes.GetValueOrDefault(code);
            if (grant is null || grant.Used || grant.ExpiresAt <= _time.GetUtcNow() || grant.ClientId != bot.AppId)
                return EntraError(400, "invalid_grant", 70008, "The provided authorization code or refresh token has expired or was already used.");
            grant.Used = true;
        }
        if (grant.RedirectUri != redirectUri)
            return EntraError(400, "invalid_grant", 50148, "The redirect URI does not match the one the code was issued for.");
        if (grant.Challenge is not null && (verifier is null
            || Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))) != grant.Challenge))
            return EntraError(400, "invalid_grant", 501481, "The Code_Verifier does not match the code_challenge supplied in the authorization request.");
        var user = grant.User;
        var now = _time.GetUtcNow();
        var idToken = new JsonObject
        {
            ["aud"] = bot.AppId, ["iss"] = $"https://{EntraHost}/{user.TenantId}/v2.0", ["iat"] = now.ToUnixTimeSeconds(),
            ["nbf"] = now.ToUnixTimeSeconds(), ["exp"] = (now + TokenLifetime).ToUnixTimeSeconds(), ["name"] = user.Name,
            ["oid"] = user.AadObjectId, ["preferred_username"] = user.UserPrincipalName,
            ["sub"] = Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(bot.AppId + user.AadObjectId))),
            ["tid"] = user.TenantId, ["ver"] = "2.0"
        };
        if (grant.Nonce is not null) idToken["nonce"] = grant.Nonce;
        var seconds = (int)TokenLifetime.TotalSeconds - 1;
        var response = new JsonObject
        {
            ["token_type"] = "Bearer", ["scope"] = "openid profile email", ["expires_in"] = seconds, ["ext_expires_in"] = seconds,
            ["access_token"] = SignJwt(_entraKey, "entra", new JsonObject
            {
                ["aud"] = "00000003-0000-0000-c000-000000000000", ["iss"] = $"https://sts.windows.net/{user.TenantId}/", ["oid"] = user.AadObjectId,
                ["tid"] = user.TenantId, ["exp"] = (now + TokenLifetime).ToUnixTimeSeconds(), ["scp"] = "openid profile email"
            }),
            ["id_token"] = SignJwt(_entraKey, "entra", idToken)
        };
        // Entra adds the account's object and tenant IDs when the client asks with client_info=1, as MSAL does.
        if (clientInfo)
            response["client_info"] = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(new JsonObject { ["uid"] = user.AadObjectId, ["utid"] = user.TenantId }.ToJsonString()));
        return Json(response);
    }

    private IResult AdminConsent(HttpContext context, string tenant)
    {
        var query = context.Request.Query;
        string? clientId = query["client_id"], redirectUri = query["redirect_uri"], state = query["state"];
        TeamsUser? user; TeamsBot? bot;
        lock (_gate) { user = _browserUser; bot = clientId is null ? null : _bots.GetValueOrDefault(clientId); }
        if (bot is null || redirectUri is null) return Results.BadRequest("AADSTS700016: the application or redirect URI is invalid.");
        if (user is null || !user.IsAdmin || !TenantMatches(tenant, user))
            return Redirect(redirectUri, ("error", "access_denied"), ("error_description", "AADSTS65004: The user declined to consent."), ("state", state));
        GrantConsent(bot, user.TenantId);
        return Redirect(redirectUri, ("admin_consent", "True"), ("tenant", user.TenantId), ("state", state), ("scope", query["scope"]));
    }

    private static bool TenantMatches(string tenant, TeamsUser user) => tenant is "common" or "organizations" || tenant == user.TenantId;

    private static IResult EntraMetadata(string tenant)
    {
        var issuerTenant = tenant is "common" or "organizations" ? "{tenantid}" : tenant;
        return Json(new JsonObject
        {
            ["issuer"] = $"https://{EntraHost}/{issuerTenant}/v2.0",
            ["authorization_endpoint"] = $"https://{EntraHost}/{tenant}/oauth2/v2.0/authorize",
            ["token_endpoint"] = $"https://{EntraHost}/{tenant}/oauth2/v2.0/token",
            ["jwks_uri"] = $"https://{EntraHost}/{tenant}/discovery/v2.0/keys",
            ["response_types_supported"] = new JsonArray("code", "id_token", "code id_token", "id_token token"),
            ["subject_types_supported"] = new JsonArray("pairwise"),
            ["id_token_signing_alg_values_supported"] = new JsonArray("RS256"),
            ["token_endpoint_auth_methods_supported"] = new JsonArray("client_secret_post", "private_key_jwt", "client_secret_basic"),
            ["scopes_supported"] = new JsonArray("openid", "profile", "email", "offline_access")
        });
    }

    private static IResult InstanceDiscovery(HttpContext context)
    {
        var authorization = context.Request.Query["authorization_endpoint"].ToString();
        var tenant = Uri.TryCreate(authorization, UriKind.Absolute, out var uri) ? uri.Segments.ElementAtOrDefault(1)?.TrimEnd('/') ?? "common" : "common";
        return Json(new JsonObject
        {
            ["tenant_discovery_endpoint"] = $"https://{EntraHost}/{tenant}/v2.0/.well-known/openid-configuration",
            ["api-version"] = "1.1",
            ["metadata"] = new JsonArray(new JsonObject
            {
                ["preferred_network"] = EntraHost, ["preferred_cache"] = "login.windows.net",
                ["aliases"] = new JsonArray(EntraHost, "login.windows.net", "login.microsoft.com", "sts.windows.net")
            })
        });
    }

    private static IResult BotFrameworkMetadata() => Json(new JsonObject
    {
        ["issuer"] = BotFrameworkAudience,
        ["authorization_endpoint"] = "https://invalid.botframework.com",
        ["jwks_uri"] = $"https://{BotFrameworkHost}/v1/.well-known/keys",
        ["id_token_signing_alg_values_supported"] = new JsonArray("RS256"),
        ["token_endpoint_auth_methods_supported"] = new JsonArray("private_key_jwt")
    });

    private IResult BotFrameworkKeys() => Json(Keys((_botFrameworkKey, "botframework", ["msteams", "webchat"]), (_unendorsedKey, "unendorsed", ["webchat"])));

    private static JsonObject Keys(params (RSA Key, string Kid, string[]? Endorsements)[] keys)
    {
        var list = new JsonArray();
        foreach (var (key, kid, endorsements) in keys)
        {
            var parameters = key.ExportParameters(false);
            var jwk = new JsonObject
            {
                ["kty"] = "RSA", ["use"] = "sig", ["kid"] = kid, ["x5t"] = kid,
                ["n"] = Base64Url.EncodeToString(parameters.Modulus), ["e"] = Base64Url.EncodeToString(parameters.Exponent)
            };
            if (endorsements is not null) jwk["endorsements"] = new JsonArray([.. endorsements.Select(e => (JsonNode)e)]);
            list.Add(jwk);
        }
        return new JsonObject { ["keys"] = list };
    }

    /// <summary>
    /// The bot an app token on a Bot Connector request belongs to: signed by the fake's Entra key, for the Bot Framework audience,
    /// unexpired, of a registered bot and issued by its home tenant. Otherwise 401, as the Bot Connector answers.
    /// </summary>
    private TeamsBot? AuthenticateBot(TeamsApiCall call, out IResult? refused)
    {
        refused = Results.Json(new JsonObject { ["message"] = "Authorization has been denied for this request." }, statusCode: 401);
        if (call.BearerToken is null || !TryReadJwt(call.BearerToken, out _, out var payload, out var signed, out var signature)
            || !_entraKey.VerifyData(signed, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            || Text(payload, "aud") != BotFrameworkAudience || NumericDate(payload["exp"]) is not { } exp || exp <= _time.GetUtcNow().ToUnixTimeSeconds())
            return null;
        TeamsBot? bot;
        lock (_gate) bot = Text(payload, "appid") is { } appId ? _bots.GetValueOrDefault(appId) : null;
        if (bot is null || Text(payload, "tid") != bot.HomeTenantId) return null;
        refused = null;
        return bot;
    }

    /// <summary>A Bot Connector token for an activity sent to the bot <paramref name="appId"/>, signed as <paramref name="signing"/> says.</summary>
    internal string SignIngressToken(string appId, string serviceUrl, TeamsSigning signing)
    {
        var now = _time.GetUtcNow() + signing.Offset;
        var payload = new JsonObject
        {
            ["serviceurl"] = signing.ServiceUrl ?? serviceUrl, ["nbf"] = now.ToUnixTimeSeconds(),
            ["exp"] = (now + TokenLifetime).ToUnixTimeSeconds(), ["iss"] = BotFrameworkAudience, ["aud"] = signing.Audience ?? appId
        };
        if (signing.UnknownKey) return SignJwt(_unknownKey, "unknown", payload);
        return signing.UnendorsedKey ? SignJwt(_unendorsedKey, "unendorsed", payload) : SignJwt(_botFrameworkKey, "botframework", payload);
    }

    /// <summary>A JWT numeric date, as a number or, as MSAL writes it in client assertions, a string.</summary>
    private static long? NumericDate(JsonNode? node) => node is JsonValue value
        ? value.TryGetValue<long>(out var number) ? number : value.TryGetValue<string>(out var text) && long.TryParse(text, out number) ? number : null
        : null;

    internal static string SignJwt(RSA key, string kid, JsonObject payload)
    {
        static string Part(JsonNode node) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(node.ToJsonString()));
        var unsigned = Part(new JsonObject { ["typ"] = "JWT", ["alg"] = "RS256", ["x5t"] = kid, ["kid"] = kid }) + "." + Part(payload);
        var signature = key.SignData(Encoding.ASCII.GetBytes(unsigned), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return unsigned + "." + Base64Url.EncodeToString(signature);
    }

    internal static bool TryReadJwt(string token, out JsonObject header, out JsonObject payload, out byte[] signed, out byte[] signature)
    {
        header = payload = null!; signed = signature = [];
        var parts = token.Split('.');
        if (parts.Length != 3) return false;
        try
        {
            header = ParseObject(Encoding.UTF8.GetString(Base64Url.DecodeFromChars(parts[0])))!;
            payload = ParseObject(Encoding.UTF8.GetString(Base64Url.DecodeFromChars(parts[1])))!;
            signature = Base64Url.DecodeFromChars(parts[2]);
        }
        catch (FormatException) { return false; }
        signed = Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]);
        return header is not null && payload is not null;
    }

    private static IResult EntraError(int status, string error, int code, string description) => Json(new JsonObject
    {
        ["error"] = error, ["error_description"] = $"AADSTS{code}: {description}", ["error_codes"] = new JsonArray(code),
        ["timestamp"] = DateTimeOffset.UtcNow.ToString("u"), ["trace_id"] = Guid.NewGuid().ToString(), ["correlation_id"] = Guid.NewGuid().ToString()
    }, status);

    private static IResult Redirect(string redirectUri, params (string Name, string? Value)[] parameters)
    {
        var query = string.Join('&', parameters.Where(p => p.Value is not null).Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value!)}"));
        return Results.Redirect(redirectUri + (redirectUri.Contains('?') ? "&" : "?") + query);
    }
}
