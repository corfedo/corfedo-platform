using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Server;
using OpenIddict.Validation;

namespace Corfedo.Identity.OAuth;

/// <summary>
/// The issuer's keys (<see cref="OAuthOptions"/>) and token lifetimes (<see cref="OAuthSettings"/>). Signing keys are RS256 or ES256; encryption
/// keys wrap content keys with RSA-OAEP (RSA) or A256KW (symmetric) and encrypt with A256CBC-HS512. The first key of each purpose is current.
/// </summary>
internal sealed class OAuthServerKeys(OAuthOptions options, OAuthSettings settings) : IConfigureOptions<OpenIddictServerOptions>
{
    public void Configure(OpenIddictServerOptions server)
    {
        foreach (var key in options.SigningKeys)
            server.SigningCredentials.Add(new SigningCredentials(key, key switch
            {
                RsaSecurityKey => SecurityAlgorithms.RsaSha256,
                ECDsaSecurityKey => SecurityAlgorithms.EcdsaSha256,
                _ => throw new InvalidOperationException($"OAuth signing key '{key.KeyId}' must be an RSA or P-256 key.")
            }));
        foreach (var key in options.EncryptionKeys)
            server.EncryptionCredentials.Add(new EncryptingCredentials(key, key switch
            {
                RsaSecurityKey => SecurityAlgorithms.RsaOAEP,
                SymmetricSecurityKey => SecurityAlgorithms.Aes256KW,
                _ => throw new InvalidOperationException($"OAuth encryption key '{key.KeyId}' must be an RSA or symmetric key.")
            }, SecurityAlgorithms.Aes256CbcHmacSha512));
        server.AccessTokenLifetime = settings.AccessTokenLifetime;
        server.AuthorizationCodeLifetime = settings.AuthorizationCodeLifetime;
        server.RefreshTokenLifetime = settings.Human.InactivityExpiry;
    }
}

/// <summary>The issuers' public verification keys for token validation; issuers and audiences are set per request.</summary>
internal sealed class OAuthValidationKeys(OAuthOptions options) : IConfigureOptions<OpenIddictValidationOptions>
{
    public void Configure(OpenIddictValidationOptions validation)
    {
        var configuration = new OpenIddict.Abstractions.OpenIddictConfiguration();
        foreach (var key in options.VerificationKeys) configuration.SigningKeys.Add(key);
        validation.Configuration = configuration;
    }
}

/// <summary>A channel whose bearer tokens this process validates (API or MCP).</summary>
public sealed record OAuthResourceChannel
{
    public required Corfedo.Contracts.Execution.InvocationChannel Channel { get; init; }
}
