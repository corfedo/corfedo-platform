using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Runtime.Execution;
using Corfedo.Testing.Integrations;
using Corfedo.Testing.Teams;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Tests.Integrations.Teams;

// The Microsoft sign-in of a Teams account link and the channel list of a Teams installation, through the Gateway against the Teams fake.
[Trait("Category", "Integration")]
public sealed class TeamsLinkAndChannelTests
{
    private const string Home = TeamsTestHost.Home, Redirect = "https://tenant-a.corfedo.test/link/callback";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Signing_in_with_microsoft_links_the_requested_user_of_the_installations_tenant_only()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        using var host = await TeamsTestHost.StartAsync(fixture, teams);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var (appId, bot) = await TeamsTestHost.TenantAppAsync(gateway, fixture, teams);
        var installation = await IntegrationTestData.TeamsInstallAsync(fixture, app: appId, workspace: Home);
        var (alex, eve) = (teams.AddUser(Home, "Alex Tester"), teams.AddUser(Home, "Eve Tester"));
        var request = await IntegrationTestData.LinkRequestAsync(fixture, installation, alex.AadObjectId);
        // The request's prompt, as Integration delivery records it, names how the app reaches Alex.
        await using (var db = fixture.TenantDb())
        {
            db.TeamsLinkPrompts.Add(new() { RequestId = request.RequestId, TenantId = fixture.Tenant, UserId = alex.Id, ServiceUrl = "https://smba.example/teams/" });
            await db.SaveChangesAsync(Ct);
        }
        using var browser = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, SslOptions = { RemoteCertificateValidationCallback = teams.CertificateValidation }
        });

        // Each attempt is a new confirmation of the request: the browser signs in at Entra as the user, chosen from Entra's account picker, in the
        // tenant the link names unless another is given, and the provider redeems the code with the app's secret and the attempt's PKCE verifier.
        // Every outcome names the provider, so the callback page can say where to ask again.
        async Task<IntegrationLinkOutcome> LinkAsync(TeamsUser user, string? tenant = null)
        {
            var started = await gateway.InvokeAsync(new ConfirmIntegrationLinkRequestRequest { RequestId = request.RequestId }, TeamsTestHost.Admin(fixture), Ct);
            var authorize = new Uri(started.AuthorizationUrl!);
            var query = QueryHelpers.ParseQuery(authorize.Query);
            Assert.Equal(("login.microsoftonline.com", $"/{Home}/oauth2/v2.0/authorize"), (authorize.Host, authorize.AbsolutePath));
            Assert.Equal(("code", "openid profile", bot.AppId, Redirect, "S256", "select_account"),
                (query["response_type"].ToString(), query["scope"].ToString(), query["client_id"].ToString(), query["redirect_uri"].ToString(),
                    query["code_challenge_method"].ToString(), query["prompt"].ToString()));
            await using (var db = fixture.TenantDb())
            {
                var attempt = await db.IntegrationLinkAttempts.OrderByDescending(x => x.CreatedAt).FirstAsync(Ct);
                Assert.Equal(query["code_challenge"].ToString(), Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(attempt.CodeVerifier))));
                Assert.Equal(attempt.AttemptId.ToString("D"), query["state"].ToString());
            }
            teams.SignInBrowser(user);
            var path = tenant is null ? authorize.PathAndQuery : authorize.PathAndQuery.Replace(Home, tenant, StringComparison.Ordinal);
            using var signedIn = await browser.GetAsync(new Uri(teams.Address, path.TrimStart('/')), Ct);
            Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);
            var callback = QueryHelpers.ParseQuery(signedIn.Headers.Location!.Query);
            Assert.StartsWith(Redirect + "?", signedIn.Headers.Location.AbsoluteUri);
            var completed = await gateway.InvokeAsync(new CompleteIntegrationLinkAttemptRequest
            {
                AttemptId = Guid.Parse(callback["state"]!), Code = callback["code"]!
            }, TeamsTestHost.Admin(fixture), Ct);
            Assert.Equal(IntegrationProviderKind.Teams, completed.Provider);
            return completed.Outcome;
        }

        // Another user of the tenant, and the requested user's object ID signed in from another tenant, are not the requested account.
        Assert.Equal(IntegrationLinkOutcome.IdentityMismatch, await LinkAsync(eve));
        Assert.Equal(IntegrationLinkOutcome.IdentityMismatch, await LinkAsync(alex with { TenantId = TeamsTestHost.Other }, TeamsTestHost.Other));
        Assert.Equal(IntegrationLinkOutcome.Linked, await LinkAsync(alex));

        var exchange = teams.CallsTo(TeamsOperations.Token)[^1];
        var form = QueryHelpers.ParseQuery(exchange.Body);
        Assert.Equal(($"/{Home}/oauth2/v2.0/token", "authorization_code", bot.AppId, "secret"),
            (exchange.Path, form["grant_type"].ToString(), form["client_id"].ToString(), form["client_secret"].ToString()));
        await using var check = fixture.TenantDb();
        var link = await check.IntegrationAccountLinks.SingleAsync(Ct);
        Assert.Equal((installation.InstallationId, alex.AadObjectId, fixture.Actor), (link.InstallationId, link.ExternalUserId, link.ActorId));
        // The link records, in its transaction, how the app reaches Alex for the notice when it is removed.
        var address = await check.TeamsUserAddresses.SingleAsync(Ct);
        Assert.Equal((installation.InstallationId, alex.AadObjectId, alex.Id, "https://smba.example/teams/", link.CreatedAt),
            (address.InstallationId, address.ExternalUserId, address.UserId, address.ServiceUrl, address.RecordedAt));
    }

    [Fact]
    public async Task A_teams_installation_lists_the_channels_of_each_team_the_agent_is_in_named_by_team()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        using var host = await TeamsTestHost.StartAsync(fixture, teams);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var (appId, bot) = await TeamsTestHost.TenantAppAsync(gateway, fixture, teams);
        var installation = await IntegrationTestData.TeamsInstallAsync(fixture, app: appId, workspace: Home);
        var alex = teams.AddUser(Home, "Alex Tester");
        var platform = teams.AddTeam(bot, [alex], "Platform", "Build", "Ops");
        var removed = teams.AddTeam(bot, [alex], "Removed");
        var chat = teams.AddGroupChat(bot, [alex]);
        await using (var db = fixture.TenantDb())
        {
            var serviceUrl = teams.ServiceUrl(Home).AbsoluteUri;
            var now = DateTimeOffset.UtcNow;
            db.TeamsConversations.AddRange(
                new TeamsConversation
                {
                    TenantId = fixture.Tenant, InstallationId = installation.InstallationId, ConversationId = platform.Id, Kind = TeamsMembershipKind.Team,
                    ServiceUrl = serviceUrl, AddedAt = now
                },
                new TeamsConversation
                {
                    TenantId = fixture.Tenant, InstallationId = installation.InstallationId, ConversationId = removed.Id, Kind = TeamsMembershipKind.Team,
                    ServiceUrl = serviceUrl, AddedAt = now, RemovedAt = now
                },
                new TeamsConversation
                {
                    TenantId = fixture.Tenant, InstallationId = installation.InstallationId, ConversationId = chat.Id, Kind = TeamsMembershipKind.GroupChat,
                    ServiceUrl = serviceUrl, AddedAt = now
                });
            await db.SaveChangesAsync(Ct);
        }

        var listed = await gateway.InvokeAsync(new ListIntegrationChannelsRequest { InstallationId = installation.InstallationId }, TeamsTestHost.Admin(fixture), Ct);

        Assert.False(listed.Truncated);
        Assert.Equal([(platform.Channel("Build").Id, "Platform / Build"), (platform.General.Id, "Platform / General"), (platform.Channel("Ops").Id, "Platform / Ops")],
            listed.Channels.Select(x => (x.Id, x.Name)));
        Assert.All(listed.Channels, x => Assert.Equal((false, true), (x.Private, x.Member)));
        Assert.Equal([$"/amer/{Home}/v3/teams/{Uri.EscapeDataString(platform.Id)}", $"/amer/{Home}/v3/teams/{Uri.EscapeDataString(platform.Id)}/conversations"],
            teams.Calls.Where(x => x.Operation is TeamsOperations.GetTeam or TeamsOperations.GetTeamChannels).Select(x => x.Path));

        // Teams refusing the list is reported as unavailable.
        teams.Inject(TeamsOperations.GetTeamChannels, TeamsFault.Error(403, "BotNotInConversationRoster", "The bot is not part of the conversation roster."));
        var refused = await Assert.ThrowsAsync<OperationFailure>(async () =>
            await gateway.InvokeAsync(new ListIntegrationChannelsRequest { InstallationId = installation.InstallationId }, TeamsTestHost.Admin(fixture), Ct));
        Assert.Equal(FailureCode.Unavailable, refused.Code);
    }
}
