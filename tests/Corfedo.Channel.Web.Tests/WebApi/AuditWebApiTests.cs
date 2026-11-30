using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Audit;

namespace Corfedo.Channel.Web.Tests.WebApi;

[Trait("Category", "Integration")]
public sealed class AuditWebApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Audit_routes_return_slack_app_subjects_and_installation_owner_references(bool recent)
    {
        await using var f = await BrowserFixture.CreateAsync(true);
        await f.LoginAsync();
        var session = await f.SessionAsync();
        var app = AuditRef.IntegrationApp(Guid.NewGuid(), "Workspace Slack app");
        var installation = AuditRef.IntegrationInstallation(Guid.NewGuid(), "Workspace Slack");
        await using (var db = f.Web.SystemDb())
        {
            db.Actors.Add(new() { ActorId = Guid.NewGuid(), Kind = ActorKind.System });
            var source = new AuditSource
            {
                ActorId = session.ActorId, TenantId = f.Tenant, Kind = AuditSourceKind.Invocation,
                Channel = AuditChannel.Browser, Origin = AuditChannel.Browser,
                CredentialKind = AuditCredentialKind.Session, CredentialReference = session.SessionId
            };
            var audit = new AuditLog(TimeProvider.System);
            audit.Append(db, source, AuditActions.IntegrationAppCreated.For(app));
            audit.Append(db, source, AuditActions.IntegrationInstalled.For(installation).With(AuditReferenceRole.Owner, app));
            audit.Append(db, source, AuditActions.IntegrationReinstalled.For(installation).With(AuditReferenceRole.Owner, app));
            await db.SaveChangesAsync(Ct);
        }

        var path = recent ? "/audit/recent-changes?limit=5" : "/audit?category=Integrations&limit=5";
        using var response = await f.Get(f.TenantPath + path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var events = recent
            ? (await response.Content.ReadFromJsonAsync<BrowserRecentAuditChanges>(Json, Ct))!.Events
            : (await response.Content.ReadFromJsonAsync<BrowserAuditPage>(Json, Ct))!.Events;
        var created = Assert.Single(events, x => x.Action == AuditActions.IntegrationAppCreated.Name);
        Assert.Equal(("IntegrationApp", app.Key, app.Label), (created.Subject.Type.ToString(), created.Subject.Key, created.Subject.Name));
        foreach (var action in new[] { AuditActions.IntegrationInstalled.Name, AuditActions.IntegrationReinstalled.Name })
        {
            var installed = Assert.Single(events, x => x.Action == action);
            Assert.Equal((BrowserAuditObjectType.IntegrationInstallation, installation.Key), (installed.Subject.Type, installed.Subject.Key));
            var owner = Assert.Single(installed.References);
            Assert.Equal(BrowserAuditObjectRole.Owner, owner.Role);
            Assert.Equal(("IntegrationApp", app.Key, app.Label), (owner.Object.Type.ToString(), owner.Object.Key, owner.Object.Name));
        }
    }
}
