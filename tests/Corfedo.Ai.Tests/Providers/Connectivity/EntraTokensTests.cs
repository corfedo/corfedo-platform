using System.Net;
using System.Text;
using Corfedo.Ai.Providers;
using Corfedo.Ai.Providers.Connectivity;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Tests.Providers.Connectivity;

public sealed class EntraTokensTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly AiProviderAzureServicePrincipal Principal = new()
    {
        TenantId = "11111111-2222-3333-4444-555555555555", ClientId = "66666666-7777-8888-9999-000000000000", ClientSecret = "client-secret"
    };

    // A token is reused until five minutes before it expires, then requested again; another stored credential has its own token.
    [Fact]
    public async Task Tokens_are_cached_per_credential_and_refreshed_before_they_expire()
    {
        var issued = 0;
        var tokens = Tokens(new TokenEndpoint(() => $$"""{"token_type":"Bearer","expires_in":3600,"access_token":"token-{{++issued}}"}"""));
        var time = new MovableTime(new(2026, 10, 31, 12, 0, 0, TimeSpan.Zero));
        var credential = Guid.NewGuid();
        const string scope = "https://ai.azure.com/.default";

        Assert.Equal("token-1", await tokens.GetAsync(credential, Principal, scope, time, Ct));
        time.Now += TimeSpan.FromMinutes(54);
        Assert.Equal("token-1", await tokens.GetAsync(credential, Principal, scope, time, Ct));
        time.Now += TimeSpan.FromMinutes(2);
        Assert.Equal("token-2", await tokens.GetAsync(credential, Principal, scope, time, Ct));
        Assert.Equal("token-3", await tokens.GetAsync(Guid.NewGuid(), Principal, scope, time, Ct));
    }

    // A rejected credential is not cached, so a later request asks Entra ID again.
    [Fact]
    public async Task Rejections_are_not_cached()
    {
        var requests = 0;
        var tokens = Tokens(new TokenEndpoint(() => { requests++; return null; }));
        var credential = Guid.NewGuid();
        for (var attempt = 0; attempt < 2; attempt++)
            await Assert.ThrowsAsync<ProviderCredentialRejectedException>(() =>
                tokens.GetAsync(credential, Principal, "https://ai.azure.com/.default", TimeProvider.System, Ct).AsTask());
        Assert.Equal(2, requests);
    }

    // The deployment's identity endpoint replaces the Azure public cloud's authority.
    [Fact]
    public async Task Token_requests_go_to_the_identity_endpoint_override()
    {
        var endpoint = new TokenEndpoint(() => """{"token_type":"Bearer","expires_in":3600,"access_token":"token"}""");
        var egress = new ProviderEgress { Mode = ProviderEgressMode.Insecure, IdentityEndpoints = new() { [ProviderIdentityService.Entra] = "http://identity.test:8400/" } };
        Assert.Equal("token", await new EntraTokens(new ProviderHttp(endpoint), egress).GetAsync(Guid.NewGuid(), Principal,
            "https://ai.azure.com/.default", TimeProvider.System, Ct));
        Assert.Equal($"http://identity.test:8400/{Principal.TenantId}/oauth2/v2.0/token", endpoint.LastUri?.AbsoluteUri);
    }

    private static EntraTokens Tokens(HttpMessageHandler endpoint) => new(new ProviderHttp(endpoint), new ProviderEgress());

    // A null body answers 401 invalid_client.
    private sealed class TokenEndpoint(Func<string?> body) : HttpMessageHandler
    {
        public Uri? LastUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            return Task.FromResult(body() is { } json
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("""{"error":"invalid_client"}""", Encoding.UTF8, "application/json") });
        }
    }

    private sealed class MovableTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
