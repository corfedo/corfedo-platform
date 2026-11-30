using System.Security.Cryptography;
using Corfedo.Contracts.Identity;
using Microsoft.IdentityModel.Tokens;

namespace Corfedo.Testing.Hosting.Identity.OAuth;

public sealed class ApiKeySigningKey : IDisposable
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    public ECDsaSecurityKey Private { get; }
    public ApiKeyPublicKey Public { get; }

    public ApiKeySigningKey()
    {
        var point = _key.ExportParameters(false).Q;
        Public = new() { Kty = "EC", Crv = "P-256", X = Base64UrlEncoder.Encode(point.X!), Y = Base64UrlEncoder.Encode(point.Y!) };
        var jwk = new JsonWebKey { Kty = Public.Kty, Crv = Public.Crv, X = Public.X, Y = Public.Y };
        Private = new(_key) { KeyId = Base64UrlEncoder.Encode(jwk.ComputeJwkThumbprint()),
            CryptoProviderFactory = new() { CacheSignatureProviders = false } };
    }

    public string Assertion(string client, string? jti = null, string? audience = null, TimeSpan? lifetime = null, TimeSpan? issued = null, bool omitJti = false) =>
        OAuthClient.Assertion(Private, SecurityAlgorithms.EcdsaSha256, client, jti, audience, lifetime, issued, omitJti);

    public void Dispose() => _key.Dispose();
}
