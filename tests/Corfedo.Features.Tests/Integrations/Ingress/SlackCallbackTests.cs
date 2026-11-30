using System.Net;
using Corfedo.Features.Integrations.Slack;
using Corfedo.Runtime.Hosting;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Execution;
using Corfedo.Features.Integrations.Slack.Composition;
using Corfedo.Host.Roles;
using Corfedo.Host.Transport;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Testing.Changes;
using Corfedo.Testing.Postgres;
using Corfedo.Troupe.AspNetCore;
using Microsoft.AspNetCore.Builder;

namespace Corfedo.Features.Tests.Integrations.Ingress;

/// <summary>Install and link callbacks of deployment apps in a multi-tenant deployment, forwarded by the finder host to the workspace.</summary>
[Trait("Category", "Integration")]
public sealed class SlackCallbackTests
{
    private static readonly HostingOptions MultiTenant = new()
    {
        Mode = HostingMode.MultiTenant, BaseDomain = "corfedo.test", FinderOrigin = new("https://app.corfedo.test/")
    };

    [Fact]
    public void Only_deployment_apps_of_a_multi_tenant_deployment_return_through_the_finder_with_the_slug_in_the_state()
    {
        var single = new HostingOptions { Mode = HostingMode.SingleTenant, PublicOrigin = new("https://code.example.test/") };
        Assert.Equal(("https://app.corfedo.test/", "team.abc"),
            (SlackAddresses.CallbackOrigin(MultiTenant, "team", true).AbsoluteUri, SlackAddresses.State(MultiTenant, "team", true, "abc")));
        Assert.Equal(("https://team.corfedo.test/", "abc"),
            (SlackAddresses.CallbackOrigin(MultiTenant, "team", false).AbsoluteUri, SlackAddresses.State(MultiTenant, "team", false, "abc")));
        Assert.Equal(("https://code.example.test/", "abc"),
            (SlackAddresses.CallbackOrigin(single, "team", true).AbsoluteUri, SlackAddresses.State(single, "team", true, "abc")));
    }

    [Fact]
    public async Task The_finder_forwards_to_the_workspace_in_the_state_and_workspace_hosts_serve_the_page()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await PostgresDatabase.CreateAsync();
        await using (var db = new CorfedoDbContext(ProductDatabaseOptions.Create(database.ConnectionString), new() { Kind = DatabaseAccessKind.System }))
        {
            var tenant = Guid.NewGuid();
            db.Tenants.Add(new() { TenantId = tenant, Name = "Team", Slug = "team" });
            db.TenantSlugs.Add(new() { Slug = "team", TenantId = tenant, CreatedAt = DateTimeOffset.UtcNow });
            db.TenantAccessStates.Add(new() { TenantId = tenant });
            await db.SaveChangesAsync(ct);
        }
        // The Slack callbacks within the web profile behind the loopback proxy; the test root serves the workspace page. The product database that
        // the workspace hosts' change feed reads resolves the current invocation, which the slice therefore composes.
        using var files = new ProfileFiles();
        var hosting = new HostingOptions
        {
            Mode = MultiTenant.Mode, BaseDomain = MultiTenant.BaseDomain, FinderOrigin = MultiTenant.FinderOrigin,
            TrustedProxies = [IPAddress.Loopback.ToString(), IPAddress.IPv6Loopback.ToString()]
        };
        await using var app = ProfileHost.BuildWebSlice("web", root =>
        {
            root.Requires<SlackCallback>().Requires<PublicListener>().Requires<OperationInvocation>().Requires<OperationCatalogueComponent>();
            root.Endpoints(endpoints => endpoints.MapFallback(() => "page"));
        }, ProfileHost.Configuration(files, hosting, await database.CreateRuntimeConnectionAsync(), null));
        await app.StartAsync(ct);
        await FeedClocks.ReadyAsync(app.Services);
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { BaseAddress = app.ListenerAddress(Uri.UriSchemeHttp, "127.0.0.1") };
        async Task<HttpResponseMessage> GetAsync(string host, string pathAndQuery)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, pathAndQuery);
            request.Headers.Host = host;
            request.Headers.Add("X-Forwarded-Proto", "https");
            return await client.SendAsync(request, ct);
        }

        using (var install = await GetAsync("app.corfedo.test", "/integrations/slack/install/callback?code=c%201&state=team.abc"))
        {
            Assert.Equal(HttpStatusCode.Redirect, install.StatusCode);
            Assert.Equal("https://team.corfedo.test/integrations/slack/install/callback?code=c%201&state=abc", install.Headers.Location!.AbsoluteUri);
        }
        // A refusal at Slack reaches the workspace page too.
        using (var refused = await GetAsync("app.corfedo.test", "/link/callback?error=access_denied&state=team.d1"))
            Assert.Equal("https://team.corfedo.test/link/callback?error=access_denied&state=d1", refused.Headers.Location!.AbsoluteUri);
        // An unknown workspace, a state without one, or two states are not forwarded.
        foreach (var state in new[] { "nobody.abc", "abc", "team.abc&state=team.def" })
            using (var unknown = await GetAsync("app.corfedo.test", "/link/callback?state=" + state))
                Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using (var page = await GetAsync("team.corfedo.test", "/link/callback?code=c&state=d1"))
            Assert.Equal("page", await page.Content.ReadAsStringAsync(ct));
        await app.StopAsync(ct);
    }
}
