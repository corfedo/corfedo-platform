using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Corfedo.Contracts.Integrations;
using Corfedo.Features.Integrations.Links;
using Corfedo.Features.Integrations.Slack;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Execution;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Integrations;
using Corfedo.Testing.Slack;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SlackWebApiComponent = Corfedo.Features.Integrations.Slack.Composition.SlackWebApi;

namespace Corfedo.Features.Tests.Integrations;

[Trait("Category", "Integration")]
public sealed class SlackAccountLinkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string ClientId = "111.222", ClientSecret = "client-secret", Redirect = "https://tenant-a.corfedo.test/link/callback";

    [Fact]
    public async Task Sign_in_with_slack_links_the_requested_user_of_the_installations_workspace_only()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        slack.AddOAuthClient(new SlackOAuthClient("A0TEST", ClientId, ClientSecret));
        using var host = await StartAsync(fixture, slack);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var installation = await IntegrationTestData.InstallAsync(fixture, app: await TenantAppAsync(gateway, fixture));
        var request = await IntegrationTestData.LinkRequestAsync(fixture, installation, "U0ADA");

        // Each attempt is a new confirmation of the request; the provider exchanges its code with its PKCE verifier.
        async Task<IntegrationLinkOutcome> LinkAsync(Func<string, SlackSignInGrant> grant)
        {
            var started = await gateway.InvokeAsync(new ConfirmIntegrationLinkRequestRequest { RequestId = request.RequestId }, Admin(fixture), Ct);
            var query = QueryHelpers.ParseQuery(new Uri(started.AuthorizationUrl!).Query);
            Assert.StartsWith(SlackAccountLinkProvider.AuthorizeUrl + "?", started.AuthorizationUrl);
            Assert.Equal(("code", "openid", ClientId, Redirect, installation.ExternalWorkspaceId, "S256"),
                (query["response_type"].ToString(), query["scope"].ToString(), query["client_id"].ToString(), query["redirect_uri"].ToString(),
                    query["team"].ToString(), query["code_challenge_method"].ToString()));
            var attempt = Guid.Parse(query["state"]!);
            await using var db = fixture.TenantDb();
            var verifier = (await db.IntegrationLinkAttempts.SingleAsync(x => x.AttemptId == attempt, Ct)).CodeVerifier;
            Assert.Equal(query["code_challenge"].ToString(), Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
            var code = "code-" + attempt.ToString("N");
            slack.AddSignInGrant(grant(code) with { CodeVerifier = verifier, RedirectUri = Redirect });
            return (await gateway.InvokeAsync(new CompleteIntegrationLinkAttemptRequest { AttemptId = attempt, Code = code }, Admin(fixture), Ct)).Outcome;
        }
        SlackSignInGrant Grant(string code, string user, string team) =>
            new() { Code = code, ClientId = ClientId, UserId = user, TeamId = team, Name = "Ada" };

        Assert.Equal(IntegrationLinkOutcome.IdentityMismatch, await LinkAsync(code => Grant(code, "U0EVE", installation.ExternalWorkspaceId)));
        Assert.Equal(IntegrationLinkOutcome.IdentityMismatch, await LinkAsync(code => Grant(code, "U0ADA", "T0OTHER")));
        Assert.Equal(IntegrationLinkOutcome.ProviderUnavailable,
            await LinkAsync(code => Grant(code, "U0ADA", installation.ExternalWorkspaceId) with { IdTokenLifetime = TimeSpan.FromMinutes(-1) }));
        Assert.Equal(IntegrationLinkOutcome.Linked, await LinkAsync(code => Grant(code, "U0ADA", installation.ExternalWorkspaceId)));

        var exchange = slack.CallsTo("openid.connect.token")[^1];
        Assert.Equal((ClientId, ClientSecret, (string?)null), (exchange.Argument("client_id"), exchange.Argument("client_secret"), exchange.Token));
        await using var check = fixture.TenantDb();
        var link = await check.IntegrationAccountLinks.SingleAsync(Ct);
        Assert.Equal((installation.InstallationId, "U0ADA", fixture.Actor), (link.InstallationId, link.ExternalUserId, link.ActorId));
    }

    [Fact]
    public async Task Confirming_a_request_without_an_account_link_provider_for_its_installation_is_provider_unavailable()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var installation = await IntegrationTestData.InstallAsync(fixture);
        var request = await IntegrationTestData.LinkRequestAsync(fixture, installation, "U0ADA");
        var invocation = ActorOperation.Context(fixture.Authority);
        await using var db = fixture.TenantDb();
        var handlers = new LinkRequestHandlers(db, invocation, new LinkSession(invocation), [], TimeProvider.System);

        var confirmed = await handlers.Handle(new ConfirmIntegrationLinkRequestRequest { RequestId = request.RequestId }, Ct);

        Assert.Equal((IntegrationLinkConfirmOutcome.ProviderUnavailable, (string?)null), (confirmed.Outcome, confirmed.AuthorizationUrl));
        await using var check = fixture.SystemDb();
        Assert.False(await check.IntegrationLinkAttempts.AnyAsync(Ct));
    }

    private static async Task<Guid> TenantAppAsync(OperationInvoker gateway, IdentityFixture fixture)
    {
        var app = (await gateway.InvokeAsync(new CreateSlackAppRequest { Name = "Corfedo", Ingress = SlackAppIngressMode.Http }, Admin(fixture), Ct)).App;
        await gateway.InvokeAsync(new SetSlackAppCredentialsRequest
        {
            AppId = app.Summary.AppId, ExpectedRevision = 1, SlackAppId = "A0TEST", ClientId = ClientId, ClientSecret = ClientSecret,
            SigningSecret = "0123456789abcdef0123456789abcdef"
        }, Admin(fixture), Ct);
        return app.Summary.AppId;
    }

    private static TrustedInvocation Admin(IdentityFixture fixture) => new(AccessTransport.TestSender(), fixture.Authority);

    private static async Task<IHost> StartAsync(IdentityFixture fixture, SlackFake slack)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway,
            overrides: builder => builder.RouteHttpClient<SlackWebApiComponent, SlackWebApi>(slack.CreateHttpHandler));
        await host.StartAsync(Ct);
        return host;
    }
}
