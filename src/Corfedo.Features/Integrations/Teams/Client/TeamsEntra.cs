using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Identity.Client;
using Microsoft.IdentityModel.JsonWebTokens;

namespace Corfedo.Features.Integrations.Teams.Client;

/// <summary>An app's Entra credential: a client secret, or a certificate with its private key as PEM.</summary>
public sealed record TeamsCredential
{
    public required Guid ApplicationId { get; init; }
    public required Guid HomeTenantId { get; init; }
    public string? ClientSecret { get; init; }
    public string? CertificatePem { get; init; }

    public override string ToString() => $"{nameof(TeamsCredential)} {ApplicationId:D}";
}

/// <summary>An app token for the Bot Connector.</summary>
public sealed record TeamsAppToken
{
    public required string AccessToken { get; init; }
    public required DateTimeOffset ExpiresOn { get; init; }

    public override string ToString() => $"{nameof(TeamsAppToken)} until {ExpiresOn:O}";
}

/// <summary>Entra refused a token request, or could not be reached: Entra's error code (<c>AADSTS…</c>) or MSAL's.</summary>
public sealed class TeamsEntraFailure(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;

    /// <summary>Whether the request may succeed when repeated: Entra was not reached, was unavailable or throttled it.</summary>
    public bool Transient => InnerException switch
    {
        MsalServiceException service => service.IsRetryable || service.StatusCode is 429 or >= 500,
        MsalException => true,
        _ => false
    };
}

/// <summary>The HTTP settings of Corfedo's calls to Microsoft.</summary>
public static class TeamsHttp
{
    /// <summary>The bound of each call.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static SocketsHttpHandler Handler() => new()
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(10), PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };
}

/// <summary>
/// App tokens from Entra through MSAL's confidential client (https://learn.microsoft.com/entra/identity-platform/v2-oauth2-client-creds-grant-flow),
/// one client per request over this client's <see cref="HttpClient"/>. A secret authenticates as itself; a certificate signs a client
/// assertion. The token is checked to name the credential's application.
/// </summary>
public sealed partial class TeamsEntra(HttpClient http)
{
    /// <summary>A token for the Bot Connector from <paramref name="tenant"/>'s token endpoint, which issues one only when the app's service
    /// principal exists there.</summary>
    public async Task<TeamsAppToken> AppTokenAsync(TeamsCredential credential, Guid tenant, CancellationToken cancellationToken)
    {
        var builder = ConfidentialClientApplicationBuilder.Create(credential.ApplicationId.ToString("D"))
            .WithAuthority(TeamsAddresses.EntraOrigin + "/" + tenant.ToString("D")).WithHttpClientFactory(new MsalHttp(http));
        using var certificate = credential.CertificatePem is { } pem ? TeamsCertificates.Load(pem) : null;
        AuthenticationResult result;
        try
        {
            builder = certificate is not null ? builder.WithCertificate(certificate, sendX5C: false)
                : builder.WithClientSecret(credential.ClientSecret ?? throw new InvalidOperationException("The credential has neither a secret nor a certificate."));
            result = await builder.Build().AcquireTokenForClient([TeamsAddresses.BotConnectorScope]).ExecuteAsync(cancellationToken);
        }
        catch (MsalServiceException error)
        {
            throw new TeamsEntraFailure(EntraCode().Match(error.Message) is { Success: true } code ? code.Value : error.ErrorCode, "Entra refused the token request.", error);
        }
        catch (MsalException error)
        {
            throw new TeamsEntraFailure(error.ErrorCode, "The token request did not reach Entra.", error);
        }
        var token = new JsonWebToken(result.AccessToken);
        if (!token.TryGetClaim("appid", out var appId) || appId.Value != credential.ApplicationId.ToString("D"))
            throw new TeamsEntraFailure("application_mismatch", "Entra issued a token for another application.");
        return new() { AccessToken = result.AccessToken, ExpiresOn = result.ExpiresOn };
    }

    /// <summary>
    /// Redeems a sign-in's authorization code with its PKCE verifier at <paramref name="tenant"/>'s token endpoint and returns the Entra object
    /// and tenant IDs its ID token names. The token comes from Entra's token endpoint over TLS in exchange for the app's credential, so its
    /// claims are read without a signature check (OpenID Connect Core 1.0 §3.1.3.7); it must name the credential's application.
    /// </summary>
    public async Task<(string ObjectId, string TenantId)> SignInAsync(TeamsCredential credential, Guid tenant, string code, string codeVerifier, Uri redirect,
        CancellationToken cancellationToken)
    {
        var builder = ConfidentialClientApplicationBuilder.Create(credential.ApplicationId.ToString("D"))
            .WithAuthority(TeamsAddresses.EntraOrigin + "/" + tenant.ToString("D")).WithRedirectUri(redirect.AbsoluteUri).WithHttpClientFactory(new MsalHttp(http));
        using var certificate = credential.CertificatePem is { } pem ? TeamsCertificates.Load(pem) : null;
        AuthenticationResult result;
        try
        {
            builder = certificate is not null ? builder.WithCertificate(certificate, sendX5C: false)
                : builder.WithClientSecret(credential.ClientSecret ?? throw new InvalidOperationException("The credential has neither a secret nor a certificate."));
            result = await builder.Build().AcquireTokenByAuthorizationCode(TeamsAddresses.ConsentScopes.Split(' '), code).WithPkceCodeVerifier(codeVerifier)
                .ExecuteAsync(cancellationToken);
        }
        catch (MsalServiceException error)
        {
            throw new TeamsEntraFailure(EntraCode().Match(error.Message) is { Success: true } match ? match.Value : error.ErrorCode, "Entra refused the sign-in.", error);
        }
        catch (MsalException error)
        {
            throw new TeamsEntraFailure(error.ErrorCode, "The sign-in did not reach Entra.", error);
        }
        var token = result.IdToken is { Length: > 0 } id ? new JsonWebToken(id) : throw new TeamsEntraFailure("no_id_token", "Entra returned no ID token.");
        if (!token.Audiences.Contains(credential.ApplicationId.ToString("D"), StringComparer.OrdinalIgnoreCase)
            || !token.TryGetClaim("oid", out var objectId) || !token.TryGetClaim("tid", out var tenantId))
            throw new TeamsEntraFailure("id_token_mismatch", "Entra's ID token names another application or no user.");
        return (objectId.Value, tenantId.Value);
    }

    [GeneratedRegex("AADSTS[0-9]{1,10}")] private static partial Regex EntraCode();

    private sealed class MsalHttp(HttpClient http) : IMsalHttpClientFactory
    {
        public HttpClient GetHttpClient() => http;
    }
}

/// <summary>Certificates as administrators provide them and as Corfedo stores them: one certificate with its RSA private key, as PEM.</summary>
public static class TeamsCertificates
{
    /// <summary>
    /// The certificate and its private key as PEM, from PKCS#12 (with its password when it has one) or PEM; null when the data is neither, has
    /// no RSA private key or the password is wrong.
    /// </summary>
    public static string? Normalize(byte[] data, string? password)
    {
        try
        {
            using var certificate = Read(data, password);
            using var key = certificate.GetRSAPrivateKey();
            return key is null ? null : certificate.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem() + "\n";
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The stored certificate with its private key.</summary>
    public static X509Certificate2 Load(string pem) => X509Certificate2.CreateFromPem(pem, pem);

    private static X509Certificate2 Read(byte[] data, string? password)
    {
        var text = Encoding.UTF8.GetString(data);
        if (text.Contains("-----BEGIN ", StringComparison.Ordinal))
            return password is null ? X509Certificate2.CreateFromPem(text, text) : X509Certificate2.CreateFromEncryptedPem(text, text, password);
        return X509CertificateLoader.LoadPkcs12(data, password, X509KeyStorageFlags.Exportable);
    }
}
