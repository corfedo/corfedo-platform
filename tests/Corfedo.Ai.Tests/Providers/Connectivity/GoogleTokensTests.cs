using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Corfedo.Ai.Providers;
using Corfedo.Ai.Providers.Connectivity;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Tests.Providers.Connectivity;

public sealed class GoogleTokensTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Scope = "https://www.googleapis.com/auth/cloud-platform";

    // The assertion is an RS256 JWT of the key, naming the account, the scope and Google's token URL for an hour; it verifies with the public key.
    [Fact]
    public void The_assertion_is_a_signed_jwt_of_the_account_and_scope()
    {
        using var rsa = RSA.Create(2048);
        var key = Key(rsa);
        var parts = GoogleTokens.Assertion(key, Scope, new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero)).Split('.');

        Assert.Equal(3, parts.Length);
        var header = JsonNode.Parse(Base64Url.DecodeFromChars(parts[0]))!;
        Assert.Equal(("RS256", "JWT", "0123abcd"), (header["alg"]!.GetValue<string>(), header["typ"]!.GetValue<string>(), header["kid"]!.GetValue<string>()));
        var claims = JsonNode.Parse(Base64Url.DecodeFromChars(parts[1]))!;
        Assert.Equal((key.ClientEmail, Scope, "https://oauth2.googleapis.com/token", 1_793_534_400L, 1_793_538_000L),
            (claims["iss"]!.GetValue<string>(), claims["scope"]!.GetValue<string>(), claims["aud"]!.GetValue<string>(), claims["iat"]!.GetValue<long>(),
                claims["exp"]!.GetValue<long>()));
        Assert.True(rsa.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Base64Url.DecodeFromChars(parts[2]), HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1));
    }

    // The deployment's identity endpoint replaces Google's token endpoint; the audience stays Google's token URL. A token is reused, and a key
    // Google rejects fails as a rejected credential.
    [Fact]
    public async Task Tokens_come_from_the_identity_endpoint_override_and_rejections_fail_the_credential()
    {
        var requests = new List<string>();
        var endpoint = new TokenEndpoint(request =>
        {
            requests.Add(request.RequestUri!.AbsoluteUri);
            return requests.Count < 3 ? """{"access_token":"google-token","expires_in":3599,"token_type":"Bearer"}""" : null;
        });
        var egress = new ProviderEgress { Mode = ProviderEgressMode.Insecure, IdentityEndpoints = new() { [ProviderIdentityService.Google] = "http://identity.test:8400/" } };
        var tokens = new GoogleTokens(new ProviderHttp(endpoint), egress);
        using var rsa = RSA.Create(2048);
        var credential = Guid.NewGuid();

        Assert.Equal("google-token", await tokens.GetAsync(credential, Key(rsa), Scope, TimeProvider.System, Ct));
        Assert.Equal("google-token", await tokens.GetAsync(credential, Key(rsa), Scope, TimeProvider.System, Ct));
        Assert.Equal("google-token", await tokens.GetAsync(Guid.NewGuid(), Key(rsa), Scope, TimeProvider.System, Ct));
        await Assert.ThrowsAsync<ProviderCredentialRejectedException>(() => tokens.GetAsync(Guid.NewGuid(), Key(rsa), Scope, TimeProvider.System, Ct).AsTask());
        Assert.Equal(Enumerable.Repeat("http://identity.test:8400/token", 3), requests);
    }

    private static AiProviderGoogleServiceAccountKey Key(RSA rsa) => new()
    {
        ClientEmail = "corfedo@my-project.iam.gserviceaccount.com", PrivateKeyId = "0123abcd", PrivateKey = rsa.ExportPkcs8PrivateKeyPem()
    };

    // A null body answers 400 invalid_grant.
    private sealed class TokenEndpoint(Func<HttpRequestMessage, string?> body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(body(request) is { } json
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":"invalid_grant"}""", Encoding.UTF8, "application/json") });
    }
}
