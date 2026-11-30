using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Corfedo.Features.Integrations.Teams.Client;

/// <summary>
/// Verifies the bearer token the Bot Connector sends with each activity
/// (https://learn.microsoft.com/azure/bot-service/rest-api/bot-framework-rest-connector-authentication#connector-to-bot): RS256 by a key of the
/// Bot Framework OpenID metadata endorsed for <c>msteams</c>, issuer <c>https://api.botframework.com</c>, the app's Entra application ID as
/// audience, its lifetime with five minutes of clock skew, and the <c>serviceurl</c> claim equal to the activity's service URL. The metadata
/// and keys are cached by the configuration manager and refreshed when a token names an unknown key.
/// </summary>
public sealed class TeamsTokenVerifier
{
    public const string Channel = "msteams";
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);
    private readonly ConfigurationManager<OpenIdConnectConfiguration> _metadata;
    private readonly JsonWebTokenHandler _handler = new();

    public TeamsTokenVerifier(IHttpClientFactory http) => _metadata = new(TeamsAddresses.BotFrameworkMetadata, new OpenIdConnectConfigurationRetriever(),
        new HttpDocumentRetriever(http.CreateClient(nameof(TeamsTokenVerifier))));

    /// <summary>Whether <paramref name="authorization"/> is a valid Bot Connector token for the application and service URL.</summary>
    public async Task<bool> VerifyAsync(string? authorization, string applicationId, string serviceUrl, CancellationToken cancellationToken)
    {
        if (authorization is null || !authorization.StartsWith("Bearer ", StringComparison.Ordinal)) return false;
        var token = authorization["Bearer ".Length..].Trim();
        if (token.Length == 0 || !_handler.CanReadToken(token)) return false;
        var result = await ValidateAsync(token, applicationId, cancellationToken);
        if (result is { IsValid: false, Exception: SecurityTokenSignatureKeyNotFoundException })
        {
            _metadata.RequestRefresh();
            result = await ValidateAsync(token, applicationId, cancellationToken);
        }
        if (!result.IsValid || result.SecurityToken is not JsonWebToken verified) return false;
        var configuration = await _metadata.GetConfigurationAsync(cancellationToken);
        var key = configuration.JsonWebKeySet.Keys.SingleOrDefault(x => x.Kid == verified.Kid);
        return key is not null && Endorsed(key) && verified.TryGetClaim("serviceurl", out var claim) && claim.Value == serviceUrl;
    }

    private async Task<TokenValidationResult> ValidateAsync(string token, string applicationId, CancellationToken cancellationToken)
    {
        var configuration = await _metadata.GetConfigurationAsync(cancellationToken);
        return await _handler.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = TeamsAddresses.BotConnectorIssuer, ValidAudience = applicationId, IssuerSigningKeys = configuration.SigningKeys,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256], ClockSkew = ClockSkew, RequireExpirationTime = true, RequireSignedTokens = true
        });
    }

    private static bool Endorsed(JsonWebKey key)
    {
        if (!key.AdditionalData.TryGetValue("endorsements", out var value)) return false;
        var element = value is JsonElement json ? json : JsonSerializer.SerializeToElement(value);
        return element.ValueKind == JsonValueKind.Array && element.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == Channel);
    }
}
