using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Corfedo.Testing.Teams;
using Microsoft.Identity.Client;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Teams.Apps;

namespace Corfedo.Features.Tests.Integrations.Teams.Client;

// MSAL 4.90.1 app tokens per app credential, the Entra sign-in that account links use, and ingress verification with
// Microsoft.IdentityModel, all against the fake.
[Trait("Category", "Integration")]
public sealed class TeamsTokenTests
{
    private const string Home = "6f0c3a41-0000-4000-8000-00000000000a", Customer = "6f0c3a41-0000-4000-8000-00000000000c";

    [Fact]
    public async Task Msal_takes_an_app_token_per_credential_from_the_home_tenant_and_caches_it()
    {
        await using var fake = await TeamsFake.StartAsync();
        var cancel = TestContext.Current.CancellationToken;
        var bot = fake.RegisterBot(Home);
        fake.AddSecret(bot, "old");
        var msal = TeamsClientFixture.Msal(fake, bot, secret: "old");

        var first = await TeamsClientFixture.AppToken(msal, cancel);
        var cached = await TeamsClientFixture.AppToken(msal, cancel);
        var token = new JsonWebToken(first.AccessToken);

        Assert.Equal((TokenSource.IdentityProvider, TokenSource.Cache), (first.AuthenticationResultMetadata.TokenSource, cached.AuthenticationResultMetadata.TokenSource));
        Assert.Equal(($"https://sts.windows.net/{Home}/", TeamsFake.BotFrameworkAudience, bot.AppId, Home),
            (token.Issuer, token.Audiences.Single(), token.GetClaim("appid").Value, token.GetClaim("tid").Value));
        var request = fake.CallsTo(TeamsOperations.Token).Single();
        Assert.Equal($"/{Home}/oauth2/v2.0/token", request.Path);
        // MSAL asks for instance discovery (cached per process), then posts to the tenant's token endpoint.
        Assert.All(fake.CallsTo(TeamsOperations.Metadata), call => Assert.Equal("/common/discovery/instance", call.Path));
        // A replaced secret is a new confidential client; the old client's next request is refused once its cached token is gone.
        fake.AddSecret(bot, "new");
        fake.RemoveSecret(bot, "old");
        var replaced = await TeamsClientFixture.AppToken(TeamsClientFixture.Msal(fake, bot, secret: "new"), cancel);
        Assert.Equal(TokenSource.IdentityProvider, replaced.AuthenticationResultMetadata.TokenSource);
        var stale = await Assert.ThrowsAsync<MsalServiceException>(() => TeamsClientFixture.AppToken(TeamsClientFixture.Msal(fake, bot, secret: "old"), cancel));
        Assert.Equal(("invalid_client", 401), (stale.ErrorCode, stale.StatusCode));
        Assert.Contains("AADSTS7000215", stale.Message);
    }

    [Fact]
    public async Task An_app_token_refused_for_its_credential_is_permanent_and_entra_unavailable_is_transient()
    {
        await using var fake = await TeamsFake.StartAsync();
        var cancel = TestContext.Current.CancellationToken;
        var bot = fake.RegisterBot(Home);
        fake.AddSecret(bot, "secret");
        using var http = new HttpClient(fake.CreateHttpHandler());
        var entra = new Corfedo.Features.Integrations.Teams.Client.TeamsEntra(http);
        Corfedo.Features.Integrations.Teams.Client.TeamsCredential Credential(string secret) =>
            new() { ApplicationId = Guid.Parse(bot.AppId), HomeTenantId = Guid.Parse(Home), ClientSecret = secret };

        var refused = await Assert.ThrowsAsync<Corfedo.Features.Integrations.Teams.Client.TeamsEntraFailure>(() =>
            entra.AppTokenAsync(Credential("wrong"), Guid.Parse(Home), cancel));
        Assert.Equal(("AADSTS7000215", false), (refused.Code, refused.Transient));

        fake.Inject(TeamsOperations.Token, TeamsFault.Error(503, "temporarily_unavailable", "AADSTS90033: A transient error has occurred."), times: 5);
        var unavailable = await Assert.ThrowsAsync<Corfedo.Features.Integrations.Teams.Client.TeamsEntraFailure>(() =>
            entra.AppTokenAsync(Credential("secret"), Guid.Parse(Home), cancel));
        Assert.True(unavailable.Transient);
    }

    [Fact]
    public async Task Msal_signs_a_client_assertion_with_a_certificate()
    {
        await using var fake = await TeamsFake.StartAsync();
        var cancel = TestContext.Current.CancellationToken;
        var bot = fake.RegisterBot(Home);
        using var key = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=Corfedo Teams app", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        fake.AddCertificate(bot, X509CertificateLoader.LoadCertificate(certificate.Export(X509ContentType.Cert)));

        var result = await TeamsClientFixture.AppToken(TeamsClientFixture.Msal(fake, bot, certificate: certificate), cancel);

        Assert.Equal(bot.AppId, new JsonWebToken(result.AccessToken).GetClaim("appid").Value);
        var form = fake.CallsTo(TeamsOperations.Token).Single().Body;
        Assert.Contains("client_assertion_type=urn%3Aietf%3Aparams%3Aoauth%3Aclient-assertion-type%3Ajwt-bearer", form);
        var assertion = new JsonWebToken(System.Web.HttpUtility.ParseQueryString(form)["client_assertion"]!);
        Assert.Equal((bot.AppId, bot.AppId), (assertion.Issuer, assertion.Subject));
        Assert.Equal(("PS256", true, false), (assertion.Alg, assertion.TryGetHeaderValue<string>("x5t#S256", out _), assertion.TryGetHeaderValue<string>("x5c", out _)));
    }

    [Fact]
    public async Task The_connector_accepts_only_tokens_of_the_home_tenant_and_another_tenant_issues_one_only_after_consent()
    {
        await using var fake = await TeamsFake.StartAsync();
        var cancel = TestContext.Current.CancellationToken;
        var bot = fake.RegisterBot(Home);
        fake.AddSecret(bot, "secret");
        var customer = fake.AddUser(Customer, "Casey Admin", isAdmin: true);
        var chat = fake.AddPersonalChat(bot, customer);

        var beforeConsent = await Assert.ThrowsAsync<MsalServiceException>(() =>
            TeamsClientFixture.AppToken(TeamsClientFixture.Msal(fake, bot, secret: "secret", tenant: Customer), cancel));
        Assert.Contains("AADSTS7000229", beforeConsent.Message);
        fake.GrantConsent(bot, Customer);
        var customerToken = await TeamsClientFixture.AppToken(TeamsClientFixture.Msal(fake, bot, secret: "secret", tenant: Customer), cancel);
        var legacyToken = await TeamsClientFixture.AppToken(TeamsClientFixture.Msal(fake, bot, secret: "secret", tenant: TeamsFake.BotFrameworkTenant), cancel);
        var homeToken = await TeamsClientFixture.AppToken(TeamsClientFixture.Msal(fake, bot, secret: "secret"), cancel);

        async Task<HttpStatusCode> Send(string token)
        {
            var client = TeamsClientFixture.Conversations(fake, _ => Task.FromResult(token));
            try
            {
                await client.SendActivityAsync(chat.Id, new MessageActivityInput().WithText("Hello"), fake.ServiceUrl(Customer),
                    requestContext: TeamsClientFixture.As(bot), cancellationToken: cancel);
                return HttpStatusCode.Created;
            }
            catch (TeamsRefusal refusal) { return refusal.Status; }
        }
        Assert.Equal(HttpStatusCode.Unauthorized, await Send(customerToken.AccessToken));
        Assert.Equal(HttpStatusCode.Unauthorized, await Send(legacyToken.AccessToken));
        Assert.Equal(HttpStatusCode.Created, await Send(homeToken.AccessToken));
    }

    [Fact]
    public async Task Admin_consent_redirects_with_the_tenant_and_the_code_flow_with_pkce_returns_a_verifiable_id_token()
    {
        await using var fake = await TeamsFake.StartAsync();
        var cancel = TestContext.Current.CancellationToken;
        var bot = fake.RegisterBot(Home);
        fake.AddSecret(bot, "secret");
        var admin = fake.AddUser(Customer, "Casey Admin", isAdmin: true);
        using var browser = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, SslOptions = { RemoteCertificateValidationCallback = fake.CertificateValidation } })
        { BaseAddress = fake.Address };
        fake.SignInBrowser(admin);

        using var consent = await browser.GetAsync($"organizations/v2.0/adminconsent?client_id={bot.AppId}&redirect_uri={Uri.EscapeDataString("https://corfedo.example/consent")}&state=s1", cancel);
        var consented = System.Web.HttpUtility.ParseQueryString(consent.Headers.Location!.Query);
        Assert.Equal(("True", Customer, "s1"), (consented["admin_consent"], consented["tenant"], consented["state"]));
        Assert.True(fake.HasConsent(bot, Customer));

        var verifier = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        const string redirect = "https://corfedo.example/link/callback";
        using var authorize = await browser.GetAsync($"{Customer}/oauth2/v2.0/authorize?client_id={bot.AppId}&response_type=code&redirect_uri=" +
            $"{Uri.EscapeDataString(redirect)}&scope=openid%20profile&state=s2&nonce=n2&code_challenge={challenge}&code_challenge_method=S256", cancel);
        var code = System.Web.HttpUtility.ParseQueryString(authorize.Headers.Location!.Query)["code"]!;
        var msal = ConfidentialClientApplicationBuilder.Create(bot.AppId).WithAuthority($"https://{TeamsFake.EntraHost}/{Customer}")
            .WithClientSecret("secret").WithRedirectUri(redirect).WithHttpClientFactory(new Factory(fake)).Build();
        var result = await msal.AcquireTokenByAuthorizationCode(["openid", "profile"], code).WithPkceCodeVerifier(verifier).ExecuteAsync(cancel);

        var metadata = new ConfigurationManager<OpenIdConnectConfiguration>($"https://{TeamsFake.EntraHost}/{Customer}/v2.0/.well-known/openid-configuration",
            new OpenIdConnectConfigurationRetriever(), new HttpDocumentRetriever(new HttpClient(fake.CreateHttpHandler())));
        var configuration = await metadata.GetConfigurationAsync(cancel);
        var validated = await new JsonWebTokenHandler().ValidateTokenAsync(result.IdToken, new TokenValidationParameters
        {
            ValidIssuer = configuration.Issuer, ValidAudience = bot.AppId, IssuerSigningKeys = configuration.SigningKeys
        });
        Assert.True(validated.IsValid, validated.Exception?.Message);
        Assert.Equal((admin.AadObjectId, Customer, "n2"), ((string)validated.Claims["oid"], (string)validated.Claims["tid"], (string)validated.Claims["nonce"]));
        var reused = await Assert.ThrowsAnyAsync<MsalServiceException>(() =>
            msal.AcquireTokenByAuthorizationCode(["openid", "profile"], code).WithPkceCodeVerifier(verifier).ExecuteAsync(cancel));
        Assert.Equal("invalid_grant", reused.ErrorCode);
    }

    [Fact]
    public async Task Ingress_tokens_verify_against_the_bot_framework_metadata_with_microsoft_identity_model()
    {
        await using var fake = await TeamsFake.StartAsync();
        var cancel = TestContext.Current.CancellationToken;
        var bot = fake.RegisterBot(Home);
        var user = fake.AddUser(Home, "Alex Tester");
        var activity = new TeamsActivities(fake, bot).PersonalMessage(fake.AddPersonalChat(bot, user), user, "hi");
        var metadata = new ConfigurationManager<OpenIdConnectConfiguration>($"https://{TeamsFake.BotFrameworkHost}/v1/.well-known/openidconfiguration",
            new OpenIdConnectConfigurationRetriever(), new HttpDocumentRetriever(new HttpClient(fake.CreateHttpHandler())));
        var configuration = await metadata.GetConfigurationAsync(cancel);
        var verdicts = new List<string>();
        var endpoint = new HttpClient(new Endpoint(async request =>
        {
            verdicts.Add(await Verify(request, configuration, bot.AppId));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var driver = new TeamsIngressDriver(endpoint, fake);
        var url = new Uri("https://corfedo.example/webhooks/teams/1");

        foreach (var signing in new[]
        {
            TeamsSigning.Valid, new TeamsSigning { Offset = TimeSpan.FromHours(-2) }, new TeamsSigning { Audience = Guid.NewGuid().ToString() },
            new TeamsSigning { UnknownKey = true }, new TeamsSigning { UnendorsedKey = true }, new TeamsSigning { ServiceUrl = "https://elsewhere.example/" },
            new TeamsSigning { NoToken = true }
        })
            await driver.SendAsync(url, bot, activity, signing, cancel);

        Assert.Equal(["valid", "SecurityTokenExpiredException", "SecurityTokenInvalidAudienceException", "SecurityTokenSignatureKeyNotFoundException",
            "not endorsed", "service URL mismatch", "no token"], verdicts);
    }

    [Fact]
    public async Task An_activity_answered_with_a_server_error_is_delivered_once_more_with_the_same_id()
    {
        await using var fake = await TeamsFake.StartAsync();
        var cancel = TestContext.Current.CancellationToken;
        var bot = fake.RegisterBot(Home);
        var user = fake.AddUser(Home, "Alex Tester");
        var activity = new TeamsActivities(fake, bot).PersonalMessage(fake.AddPersonalChat(bot, user), user, "hi");
        var statuses = new Queue<HttpStatusCode>([HttpStatusCode.InternalServerError, HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable,
            HttpStatusCode.ServiceUnavailable, HttpStatusCode.BadRequest]);
        var ids = new List<string>();
        var driver = new TeamsIngressDriver(new HttpClient(new Endpoint(async request =>
        {
            ids.Add((string)JsonNode.Parse(await request.Content!.ReadAsStringAsync())!["id"]!);
            return new HttpResponseMessage(statuses.Dequeue());
        })), fake);
        var url = new Uri("https://corfedo.example/webhooks/teams/1");

        var recovered = await driver.SendAsync(url, bot, activity, cancellationToken: cancel);
        var failed = await driver.SendAsync(url, bot, activity, cancellationToken: cancel);
        var refused = await driver.SendAsync(url, bot, activity, cancellationToken: cancel);

        Assert.Equal([500, 200], recovered.Attempts.Select(attempt => attempt.StatusCode!.Value));
        Assert.Equal([503, 503], failed.Attempts.Select(attempt => attempt.StatusCode!.Value));
        Assert.Equal([400], refused.Attempts.Select(attempt => attempt.StatusCode!.Value));
        Assert.Single(ids.Distinct());
    }

    /// <summary>The checks of Microsoft's Bot Connector authentication: issuer, audience, lifetime, signature, endorsement and service URL.</summary>
    private static async Task<string> Verify(HttpRequestMessage request, OpenIdConnectConfiguration configuration, string appId)
    {
        if (request.Headers.Authorization is not { Scheme: "Bearer", Parameter: { } token }) return "no token";
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = TeamsFake.BotFrameworkAudience, ValidAudience = appId, IssuerSigningKeys = configuration.SigningKeys, ClockSkew = TimeSpan.FromMinutes(5)
        });
        if (!result.IsValid) return result.Exception!.GetType().Name;
        var key = configuration.JsonWebKeySet.Keys.Single(candidate => candidate.Kid == ((JsonWebToken)result.SecurityToken).Kid);
        if (!key.AdditionalData.TryGetValue("endorsements", out var endorsements) || !endorsements.ToString()!.Contains("\"msteams\"")) return "not endorsed";
        var activity = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!;
        return result.Claims["serviceurl"] as string == (string?)activity["serviceUrl"] ? "valid" : "service URL mismatch";
    }

    private sealed class Endpoint(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request);
    }

    private sealed class Factory(TeamsFake fake) : IMsalHttpClientFactory
    {
        private readonly HttpClient _http = new(fake.CreateHttpHandler());
        public HttpClient GetHttpClient() => _http;
    }
}
