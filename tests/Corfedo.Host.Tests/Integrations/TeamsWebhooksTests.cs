using System.Net;
using System.Security.Cryptography;
using System.Web;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Execution;
using Corfedo.Features.Integrations.Teams;
using Corfedo.Runtime.Persistence;
using Corfedo.Testing.Postgres;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Host.Tests.Integrations;

/// <summary>
/// The real Host executable in the webhooks role alone, on its own grant set, behind a simulated trusted TLS-terminating proxy: the Teams
/// messaging endpoint's refusals, and the forwarded consent link and callback, which record consent on a pending binding without a session.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TeamsWebhooksTests : IAsyncLifetime
{
    private const string Workspace = "acme.corfedo.test", Home = "6f0c3a41-0000-4000-8000-00000000000a", Customer = "6f0c3a41-0000-4000-8000-00000000000c";
    private static readonly Guid ApplicationId = Guid.Parse("7158e5a2-4050-46c4-9944-b5d108b1055f");
    private PostgresDatabase _database = null!;
    private string _directory = null!;
    private Guid _app, _pending;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _database = await PostgresDatabase.CreateAsync();
        _directory = Path.Combine(Path.GetTempPath(), "corfedo-webhooks-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        File.WriteAllBytes(Path.Combine(_directory, "host-v1.key"), RandomNumberGenerator.GetBytes(32));
        File.WriteAllText(Path.Combine(_directory, "active-key"), "host-v1\n");
        await using var db = Db();
        Guid tenant = Guid.NewGuid(), actor = Guid.NewGuid();
        (_app, _pending) = (Guid.NewGuid(), Guid.NewGuid());
        db.AddRange(new Tenant { TenantId = tenant, Name = "Acme", Slug = "acme" }, new TenantAccessState { TenantId = tenant },
            new TenantSlug { Slug = "acme", TenantId = tenant, CreatedAt = DateTimeOffset.UtcNow },
            new Actor { ActorId = actor, Kind = ActorKind.User }, new TenantMembership { TenantId = tenant, ActorId = actor, Role = MembershipRole.Administrator });
        await db.SaveChangesAsync(Ct);
        db.IntegrationApps.Add(new IntegrationApp
        {
            AppId = _app, Provider = IntegrationProvider.Teams, TenantId = tenant, Name = "Corfedo", State = IntegrationAppState.Ready, CreatedAt = DateTimeOffset.UtcNow
        });
        db.TeamsApps.Add(new TeamsApp { AppId = _app, TenantId = tenant, Audience = TeamsAppAudience.SingleOrganization, ApplicationId = ApplicationId, HomeTenantId = Guid.Parse(Home) });
        db.IntegrationPendingInstalls.Add(new IntegrationPendingInstall
        {
            PendingId = _pending, TenantId = tenant, ActorId = actor, SessionId = Guid.NewGuid(), AppId = _app, CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow + TeamsPendingBinding.ForwardedLifetime
        });
        db.TeamsPendingBindings.Add(new TeamsPendingBinding { PendingId = _pending, TenantId = tenant, TenantName = "Customer", Forwarded = true });
        await db.SaveChangesAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    [Fact]
    public async Task A_forwarded_consent_link_leads_to_admin_consent_and_its_callback_records_the_consenting_tenant_once()
    {
        await using var host = await StartAsync();
        using var http = Client(await host.ListeningAsync(TimeSpan.FromSeconds(60)), Workspace);
        await ReadyAsync(http, host);

        using var link = await http.GetAsync(TeamsAddresses.ForwardedConsentPathPrefix + _pending.ToString("N"), Ct);
        Assert.Equal(HttpStatusCode.Redirect, link.StatusCode);
        var consent = link.Headers.Location!;
        var query = HttpUtility.ParseQueryString(consent.Query);
        Assert.Equal(($"/{Home}/v2.0/adminconsent", ApplicationId.ToString("D"), _pending.ToString("D"), "https://acme.corfedo.test/webhooks/teams/consent/callback"),
            (consent.AbsolutePath, query["client_id"], query["state"], query["redirect_uri"]));
        Assert.Equal("no-referrer", link.Headers.GetValues("Referrer-Policy").Single());

        var callback = $"{TeamsAddresses.ForwardedConsentCallbackPath}?admin_consent=True&tenant={Customer}&state={_pending:D}";
        using (var recorded = await http.GetAsync(callback, Ct))
        {
            Assert.Equal(HttpStatusCode.OK, recorded.StatusCode);
            Assert.Contains("Consent recorded.", await recorded.Content.ReadAsStringAsync(Ct));
        }
        await using (var db = Db())
        {
            var binding = await db.TeamsPendingBindings.IgnoreQueryFilters().SingleAsync(Ct);
            Assert.Equal((TeamsConsentOutcome.Granted, (Guid?)Guid.Parse(Customer)), (binding.Consent, binding.ConsentTenantId));
        }
        // Consent is recorded once; afterwards the link and the callback answer that they no longer work.
        using var again = await http.GetAsync(callback.Replace(Customer, Home), Ct);
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        using var stale = await http.GetAsync(TeamsAddresses.ForwardedConsentPathPrefix + _pending.ToString("N"), Ct);
        Assert.Equal(HttpStatusCode.NotFound, stale.StatusCode);
        Assert.Contains("This link no longer works.", await stale.Content.ReadAsStringAsync(Ct));
        await using (var db = Db()) Assert.Equal(Guid.Parse(Customer), (await db.TeamsPendingBindings.IgnoreQueryFilters().SingleAsync(Ct)).ConsentTenantId);
    }

    [Fact]
    public async Task The_messaging_endpoint_refuses_an_unknown_app_and_an_activity_without_a_bot_connector_token()
    {
        await using var host = await StartAsync();
        using var http = Client(await host.ListeningAsync(TimeSpan.FromSeconds(60)), Workspace);
        await ReadyAsync(http, host);
        const string activity = """{"type":"message","id":"1","serviceUrl":"https://smba.trafficmanager.net/amer/","conversation":{"id":"a:1"}}""";

        using var unknown = await http.PostAsync(TeamsAddresses.MessagingPathPrefix + Guid.NewGuid().ToString("N"), Json(activity), Ct);
        using var unsigned = await http.PostAsync(TeamsAddresses.MessagingPathPrefix + _app.ToString("N"), Json(activity), Ct);
        using var malformed = await http.PostAsync(TeamsAddresses.MessagingPathPrefix + _app.ToString("N"), Json("not json"), Ct);

        Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.Unauthorized, HttpStatusCode.BadRequest), (unknown.StatusCode, unsigned.StatusCode, malformed.StatusCode));
        await using var db = Db();
        Assert.False(await db.IntegrationInboundRecords.AnyAsync(Ct));
    }

    private static StringContent Json(string body) => new(body, System.Text.Encoding.UTF8, "application/json");

    private CorfedoDbContext Db() =>
        new(ProductDatabaseOptions.Create(_database.ConnectionString), new DatabaseAccessScope { Kind = DatabaseAccessKind.System });

    private async Task<HostProcess> StartAsync() => HostProcess.Start(["serve", "--profile", "webhooks"], new Dictionary<string, string>
    {
        ["CORFEDO_ConnectionStrings__Corfedo"] = await _database.CreateConnectionAsync(GrantSet.Webhooks), ["CORFEDO_Secrets__KeyDirectory"] = _directory,
        ["CORFEDO_Hosting__Mode"] = "MultiTenant", ["CORFEDO_Hosting__BaseDomain"] = "corfedo.test", ["CORFEDO_Hosting__FinderOrigin"] = "https://app.corfedo.test/",
        ["CORFEDO_Hosting__TrustedProxies__0"] = "127.0.0.1", ["CORFEDO_Hosting__TrustedProxies__1"] = "::1"
    });

    private static async Task ReadyAsync(HttpClient http, HostProcess host)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        HttpResponseMessage ready;
        // A readiness probe reaches the process directly: the health endpoints do not answer a request the trusted proxy forwards.
        using var direct = new HttpClient { BaseAddress = http.BaseAddress };
        do { ready = await direct.GetAsync("/health/ready", Ct); if (ready.IsSuccessStatusCode) break; await Task.Delay(250, Ct); } while (DateTime.UtcNow < deadline);
        Assert.True(ready.IsSuccessStatusCode, host.Output);
    }

    private static HttpClient Client(Uri address, string host) =>
        new(new Proxy(address, host) { InnerHandler = new HttpClientHandler { AllowAutoRedirect = false } }) { BaseAddress = address, Timeout = TimeSpan.FromSeconds(15) };

    private sealed class Proxy(Uri address, string host) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.RequestUri = new Uri(address, request.RequestUri!.PathAndQuery);
            request.Headers.Host = host;
            request.Headers.Add("X-Forwarded-Proto", "https");
            return base.SendAsync(request, cancellationToken);
        }
    }
}
