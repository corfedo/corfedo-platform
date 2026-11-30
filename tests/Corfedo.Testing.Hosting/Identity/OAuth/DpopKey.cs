using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.IdentityModel.Tokens;

namespace Corfedo.Testing.Hosting.Identity.OAuth;

/// <summary>Client-owned P-256 proof key for public HTTP protocol tests.</summary>
public sealed class DpopKey : IDisposable
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    public string Thumbprint => Base64UrlEncoder.Encode(new JsonWebKey(PublicJwk().ToJsonString()).ComputeJwkThumbprint());

    /// <summary>
    /// A client of the resource's workspace host that proves possession on every request; by default the API resource of the host that
    /// issued the token.
    /// </summary>
    public HttpClient Client(TestServer server, string token, Uri? resource = null)
    {
        resource ??= Corfedo.Contracts.Hosting.WorkspaceResources.Api(new Uri("https://" + OAuthClient.Host(token) + "/"));
        return server.Client(handler: new RequestProofHandler(this, token, resource), host: resource.Host);
    }

    public string Proof(string method = "POST", Uri? endpoint = null, string? accessToken = null,
        string? jti = null, DateTimeOffset? issuedAt = null, Action<JsonObject>? change = null)
    {
        var header = new JsonObject { ["typ"] = "dpop+jwt", ["alg"] = "ES256", ["jwk"] = PublicJwk() };
        var payload = new JsonObject
        {
            ["jti"] = jti ?? Guid.NewGuid().ToString("N"), ["htm"] = method,
            ["htu"] = (endpoint ?? new Uri(OAuthWorld.IssuerUri, "oauth/token")).AbsoluteUri,
            ["iat"] = (issuedAt ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds()
        };
        if (accessToken is not null) payload["ath"] = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(accessToken)));
        change?.Invoke(payload);
        var signed = Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(header.ToJsonString())) + "."
            + Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(payload.ToJsonString()));
        return signed + "." + Base64UrlEncoder.Encode(_key.SignData(Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    private JsonObject PublicJwk()
    {
        var point = _key.ExportParameters(false).Q;
        return new() { ["kty"] = "EC", ["crv"] = "P-256", ["x"] = Base64UrlEncoder.Encode(point.X!), ["y"] = Base64UrlEncoder.Encode(point.Y!) };
    }

    public void Dispose() => _key.Dispose();

    private sealed class RequestProofHandler(DpopKey key, string token, Uri resource) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Authorization = new("DPoP", token);
            request.Headers.Add("DPoP", key.Proof(request.Method.Method,
                new Uri(resource.GetLeftPart(UriPartial.Authority) + request.RequestUri!.AbsolutePath), token));
            return base.SendAsync(request, cancellationToken);
        }
    }
}
