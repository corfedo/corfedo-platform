using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Data.Entities.Integrations;
using Microsoft.EntityFrameworkCore;
using Corfedo.Testing.Integrations;

namespace Corfedo.Channel.Web.Tests.WebApi;

[Trait("Category", "Integration")]
public sealed class IntegrationWebApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Integration administration routes dispatch the Gateway operations, map revisions as decimal strings and require the antiforgery token.
    [Fact]
    public async Task Integration_routes_dispatch_the_gateway_operations_and_return_browser_shapes()
    {
        await using var f = await BrowserFixture.CreateAsync(true);
        var app = new SlackApp { AppId = Guid.NewGuid(), TenantId = f.Tenant, Ingress = SlackAppIngress.Http };
        IntegrationInstallation installation;
        IntegrationAccountLink link;
        await using (var db = f.Web.SystemDb())
        {
            var actor = (await db.Actors.SingleAsync(Ct)).ActorId;
            installation = new()
            {
                InstallationId = Guid.NewGuid(), TenantId = f.Tenant, Provider = IntegrationProvider.Slack, AppId = app.AppId, ExternalWorkspaceId = "T0ACME",
                ExternalWorkspaceName = "Acme", BotUserId = "U0BOT", Scopes = ["chat:write"], State = IntegrationInstallationState.Active, InstalledByActorId = actor,
                InstalledAt = DateTimeOffset.UtcNow
            };
            link = new()
            {
                LinkId = Guid.NewGuid(), TenantId = f.Tenant, InstallationId = installation.InstallationId, ExternalUserId = "U0ADA", ExternalDisplayName = "Ada",
                ActorId = actor, CreatedAt = DateTimeOffset.UtcNow
            };
            db.AddSlackApp(app);
            db.IntegrationInstallations.Add(installation);
            db.IntegrationAccountLinks.Add(link);
            await db.SaveChangesAsync(Ct);
        }
        var root = f.TenantPath + "/integrations";
        var path = $"{root}/installations/{installation.InstallationId}";
        await f.LoginAsync();
        var csrf = (await f.SessionAsync()).AntiforgeryToken;

        var listed = Assert.Single((await ReadAsync<BrowserIntegrationList>(await f.Get(root + "/installations"))).Installations);
        Assert.Equal((installation.InstallationId, "Acme", BrowserIntegrationStatus.Active, "1"), (listed.InstallationId, listed.ExternalWorkspaceName, listed.Status, listed.Revision));
        var detail = await ReadAsync<BrowserIntegration>(await f.Get(path));
        Assert.Equal((BrowserIntegrationSelectionMode.All, 1, (BrowserIntegrationProfile?)null), (detail.Selection.Mode, detail.LinkedAccountCount, detail.Profile));

        var change = new BrowserIntegrationChange { ExpectedRevision = "1", SelectionMode = BrowserIntegrationSelectionMode.All, Channels = [new() { Id = "C0ENG", Name = "engineering" }],
            ChannelMode = BrowserIntegrationChannelMode.Selected };
        await FailsAsync(await f.Post(path, change), HttpStatusCode.BadRequest, "antiforgery_failed");
        await FailsAsync(await f.Post(path, change with { SelectionMode = BrowserIntegrationSelectionMode.Only, RepositoryIds = ["first"] }, csrf),
            HttpStatusCode.BadRequest, "invalid_argument");
        var changed = await ReadAsync<BrowserIntegration>(await f.Post(path, change, csrf));
        Assert.Equal(("2", "C0ENG", "engineering", BrowserIntegrationChannelMode.Selected),
            (changed.Summary.Revision, Assert.Single(changed.Channels).Id, changed.Channels[0].Name, changed.ChannelMode));
        await FailsAsync(await f.Post(path, change, csrf), HttpStatusCode.Conflict, "revision_changed");

        // Channels are listed through the installation's bot token, which this installation does not have.
        await FailsAsync(await f.Get(path + "/channels"), HttpStatusCode.Conflict, "conflict");

        var health = await ReadAsync<BrowserDeliveryHealth>(await f.Get(path + "/delivery-health"));
        Assert.Equal(((int?)null, (DateTimeOffset?)null, 0), (health.SocketConnections, health.LastEventAt, health.Questions.Count));

        var links = await ReadAsync<BrowserIntegrationLinkPage>(await f.Get(path + "/links?limit=10"));
        Assert.Equal((link.LinkId, "Ada", (string?)null), (Assert.Single(links.Links).LinkId, links.Links[0].ExternalDisplayName, links.NextCursor));
        using (var removed = await f.Post($"{path}/links/{link.LinkId}/remove", new { }, csrf)) Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.Empty((await ReadAsync<BrowserIntegrationLinkPage>(await f.Get(path + "/links"))).Links);

        var apps = await ReadAsync<BrowserSlackAppList>(await f.Get(root + "/slack/apps"));
        Assert.Equal((app.AppId, BrowserSlackAppKind.Tenant, BrowserSlackAppStatus.Draft, "1"), (apps.Apps[0].AppId, apps.Apps[0].Kind, apps.Apps[0].Status, apps.Apps[0].Revision));
        BrowserSlackApp created;
        using (var response = await f.Post(root + "/slack/apps", new BrowserSlackAppCreate { Name = "Ours", Ingress = BrowserSlackAppIngress.Socket }, csrf))
        {
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            created = (await response.Content.ReadFromJsonAsync<BrowserSlackApp>(Json, Ct))!;
        }
        Assert.Equal((BrowserSlackAppIngress.Socket, false, (string?)null), (created.Summary.Ingress, created.AppTokenSet, created.RequestUrl));
        Assert.Contains("socket_mode_enabled", created.Manifest);
        await FailsAsync(await f.Post($"{root}/slack/apps/{created.Summary.AppId}/credentials", new BrowserSlackAppCredentials
            { ExpectedRevision = "1", SlackAppId = "not-an-app", ClientId = "1.2" }, csrf), HttpStatusCode.BadRequest, "invalid_argument");
        var disabled = await ReadAsync<BrowserSlackApp>(await f.Post($"{root}/slack/apps/{created.Summary.AppId}/enabled",
            new BrowserSlackAppEnabled { ExpectedRevision = "1", Enabled = false }, csrf));
        Assert.Equal((BrowserSlackAppStatus.Disabled, "2"), (disabled.Summary.Status, disabled.Summary.Revision));
        Assert.Equal(created.Summary.AppId, (await ReadAsync<BrowserSlackApp>(await f.Get($"{root}/slack/apps/{created.Summary.AppId}"))).Summary.AppId);

        var suspended = await ReadAsync<BrowserIntegration>(await f.Post(path + "/suspend", new BrowserIntegrationStateChange { ExpectedRevision = "2" }, csrf));
        Assert.Equal((BrowserIntegrationStatus.Suspended, "3"), (suspended.Summary.Status, suspended.Summary.Revision));
        var resumed = await ReadAsync<BrowserIntegration>(await f.Post(path + "/resume", new BrowserIntegrationStateChange { ExpectedRevision = "3" }, csrf));
        Assert.Equal(BrowserIntegrationStatus.Active, resumed.Summary.Status);
        var uninstalled = await ReadAsync<BrowserIntegration>(await f.Post(path + "/uninstall", new BrowserIntegrationStateChange { ExpectedRevision = "4" }, csrf));
        Assert.Equal(BrowserIntegrationStatus.Uninstalled, uninstalled.Summary.Status);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
            return (await response.Content.ReadFromJsonAsync<T>(Json, Ct))!;
        }
    }

    private static async Task FailsAsync(HttpResponseMessage response, HttpStatusCode status, string error)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(Ct);
            Assert.True(response.StatusCode == status, $"{response.StatusCode}: {body}");
            Assert.Equal(error, JsonSerializer.Deserialize<BrowserFailure>(body, Json)!.Error);
        }
    }
}
