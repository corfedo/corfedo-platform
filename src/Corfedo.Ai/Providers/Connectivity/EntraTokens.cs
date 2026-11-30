using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Providers.Connectivity;

/// <summary>
/// Entra ID access tokens of service principal credentials, requested with the OAuth 2.0 client credentials grant from the Azure public
/// cloud's token endpoint, or the deployment's identity endpoint for Entra ID, and cached by <see cref="AccessTokenCache"/>.
/// </summary>
public sealed class EntraTokens(ProviderHttp http, ProviderEgress egress)
{
    private readonly string _authority = (egress.IdentityEndpoint(ProviderIdentityService.Entra) ?? "https://login.microsoftonline.com").TrimEnd('/');
    private readonly AccessTokenCache _tokens = new(http.Client(ProviderAuthentication.None), "Entra ID", "Entra ID rejected the service principal.");

    /// <summary>
    /// An access token of the stored credential <paramref name="credentialId"/> for <paramref name="scope"/>. A rejected credential fails with
    /// <see cref="ProviderCredentialRejectedException"/>; other failures with an <see cref="HttpRequestException"/>.
    /// </summary>
    public ValueTask<string> GetAsync(Guid credentialId, AiProviderAzureServicePrincipal principal, string scope, TimeProvider time,
        CancellationToken cancellationToken) =>
        _tokens.GetAsync(credentialId, scope, _ => new(HttpMethod.Post, $"{_authority}/{Uri.EscapeDataString(principal.TenantId)}/oauth2/v2.0/token")
        {
            Content = new FormUrlEncodedContent([
                new("grant_type", "client_credentials"), new("client_id", principal.ClientId), new("client_secret", principal.ClientSecret),
                new("scope", scope)
            ])
        }, time, cancellationToken);
}
