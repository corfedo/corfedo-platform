using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Providers.Connectivity;

/// <summary>
/// Google access tokens of service account keys, requested with the JWT bearer grant (RFC 7523) from Google's token endpoint, or the
/// deployment's identity endpoint for Google, and cached by <see cref="AccessTokenCache"/>. The assertion is an RS256 JWT signed with the
/// key, naming the account, the scope and Google's token URL as its audience, valid for an hour.
/// </summary>
public sealed class GoogleTokens(ProviderHttp http, ProviderEgress egress)
{
    private const string Audience = "https://oauth2.googleapis.com/token";
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    private readonly string _endpoint = (egress.IdentityEndpoint(ProviderIdentityService.Google) ?? "https://oauth2.googleapis.com").TrimEnd('/') + "/token";
    private readonly AccessTokenCache _tokens = new(http.Client(ProviderAuthentication.None), "Google", "Google rejected the service account key.");

    /// <summary>
    /// An access token of the stored credential <paramref name="credentialId"/> for <paramref name="scope"/>. A rejected key fails with
    /// <see cref="ProviderCredentialRejectedException"/>; other failures with an <see cref="HttpRequestException"/>.
    /// </summary>
    public ValueTask<string> GetAsync(Guid credentialId, AiProviderGoogleServiceAccountKey key, string scope, TimeProvider time,
        CancellationToken cancellationToken) =>
        _tokens.GetAsync(credentialId, scope, now => new(HttpMethod.Post, _endpoint)
        {
            Content = new FormUrlEncodedContent([
                new("grant_type", "urn:ietf:params:oauth:grant-type:jwt-bearer"), new("assertion", Assertion(key, scope, now))
            ])
        }, time, cancellationToken);

    internal static string Assertion(AiProviderGoogleServiceAccountKey key, string scope, DateTimeOffset now)
    {
        var issued = now.ToUnixTimeSeconds();
        var header = JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT", kid = key.PrivateKeyId });
        var claims = JsonSerializer.SerializeToUtf8Bytes(new
        {
            iss = key.ClientEmail, scope, aud = Audience, iat = issued, exp = issued + (long)Lifetime.TotalSeconds
        });
        var signed = Base64Url.EncodeToString(header) + "." + Base64Url.EncodeToString(claims);
        using var rsa = RSA.Create();
        rsa.ImportFromPem(key.PrivateKey);
        return signed + "." + Base64Url.EncodeToString(rsa.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }
}
