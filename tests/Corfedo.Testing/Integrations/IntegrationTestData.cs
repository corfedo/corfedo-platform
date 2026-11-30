using System.Text;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Testing.Integrations;

/// <summary>Seeds integration installations directly; installs through a provider are not part of these tests.</summary>
public static class IntegrationTestData
{
    /// <summary>A draft tenant app without credentials, which installations seeded here reference.</summary>
    public static async Task<SlackApp> AppAsync(IdentityFixture fixture, Guid? tenant = null)
    {
        var app = new SlackApp { AppId = Guid.NewGuid(), TenantId = tenant ?? fixture.Tenant, Ingress = SlackAppIngress.Http };
        await using var db = fixture.SystemDb();
        db.AddSlackApp(app);
        await db.SaveChangesAsync();
        return app;
    }

    /// <summary>
    /// A tenant app with Socket Mode and every credential, its client secret and app-level token in tenant envelopes of
    /// <paramref name="encryption"/>; the Slack-side purposes match the app handlers'.
    /// </summary>
    public static async Task<SlackApp> SocketAppAsync(IdentityFixture fixture, SecretEncryption encryption, string slackAppId, string appToken,
        IntegrationAppState state = IntegrationAppState.Ready)
    {
        await using var db = fixture.TenantDb();
        var secrets = new SecretStorage(db, encryption);
        var app = new SlackApp
        {
            AppId = Guid.NewGuid(), TenantId = fixture.Tenant, Ingress = SlackAppIngress.Socket, SlackAppId = slackAppId,
            ClientId = "1.2", ClientSecretId = secrets.AddTenant(fixture.Tenant, "slack-client-secret", "client-secret"u8),
            AppTokenSecretId = secrets.AddTenant(fixture.Tenant, "slack-app-token", Encoding.UTF8.GetBytes(appToken))
        };
        db.AddSlackApp(app, state: state);
        await db.SaveChangesAsync();
        return app;
    }

    /// <summary>Adds a Slack app with its shared row (<see cref="IntegrationApp"/>) of the app's ID and tenant.</summary>
    public static IntegrationApp AddSlackApp(this CorfedoDbContext db, SlackApp app, string name = "Corfedo",
        IntegrationAppState state = IntegrationAppState.Draft)
    {
        var shared = new IntegrationApp
        {
            AppId = app.AppId, Provider = IntegrationProvider.Slack, TenantId = app.TenantId, Name = name, State = state, CreatedAt = DateTimeOffset.UtcNow
        };
        db.IntegrationApps.Add(shared);
        db.SlackApps.Add(app);
        return shared;
    }

    /// <summary>Sets an app's state, advancing its revision as an administrator's change does; its announcement is the caller's.</summary>
    public static async Task<long> SetAppStateAsync(CorfedoDbContext db, Guid appId, IntegrationAppState state) =>
        (await db.Database.SqlQuery<long>($"""
            UPDATE channels.integration_apps SET "State" = {(int)state}, "Revision" = "Revision" + 1 WHERE "AppId" = {appId} RETURNING "Revision" AS "Value"
            """).ToListAsync()).Single();

    public static async Task<IntegrationInstallation> InstallAsync(IdentityFixture fixture, Guid? profile = null, Guid? tenant = null,
        IntegrationInstallationState state = IntegrationInstallationState.Active, Guid? app = null, string? workspace = null)
    {
        var installation = new IntegrationInstallation
        {
            InstallationId = Guid.NewGuid(), TenantId = tenant ?? fixture.Tenant, Provider = IntegrationProvider.Slack,
            AppId = app ?? (await AppAsync(fixture, tenant)).AppId,
            ExternalWorkspaceId = workspace ?? "T" + Guid.NewGuid().ToString("N")[..10].ToUpperInvariant(), ExternalWorkspaceName = "Acme", BotUserId = "U0BOT",
            Scopes = ["chat:write", "im:history"], ProfileId = profile, State = state, InstalledByActorId = fixture.Actor,
            InstalledAt = DateTimeOffset.UtcNow, UninstalledAt = state == IntegrationInstallationState.Uninstalled ? DateTimeOffset.UtcNow : null
        };
        await using var db = fixture.SystemDb();
        db.IntegrationInstallations.Add(installation);
        await db.SaveChangesAsync();
        return installation;
    }

    /// <summary>
    /// An active installation of a Teams app in an Entra tenant: of <paramref name="app"/>, or of a new app's shared row only, since Teams' own app
    /// record is not part of these tests. Its workspace is the Entra tenant ID (<paramref name="workspace"/>, or a new one) and its bot the app's
    /// Teams ID.
    /// </summary>
    public static async Task<IntegrationInstallation> TeamsInstallAsync(IdentityFixture fixture, Guid? profile = null, Guid? app = null, string? workspace = null)
    {
        var shared = app is null ? new IntegrationApp
        {
            AppId = Guid.NewGuid(), Provider = IntegrationProvider.Teams, TenantId = fixture.Tenant, Name = "Corfedo", State = IntegrationAppState.Ready,
            CreatedAt = DateTimeOffset.UtcNow
        } : null;
        var installation = new IntegrationInstallation
        {
            InstallationId = Guid.NewGuid(), TenantId = fixture.Tenant, Provider = IntegrationProvider.Teams, AppId = app ?? shared!.AppId,
            ExternalWorkspaceId = workspace ?? Guid.NewGuid().ToString("D"), ExternalWorkspaceName = "Contoso", BotUserId = "28:" + Guid.NewGuid().ToString("D"),
            ProfileId = profile, State = IntegrationInstallationState.Active, InstalledByActorId = fixture.Actor, InstalledAt = DateTimeOffset.UtcNow
        };
        await using var db = fixture.SystemDb();
        if (shared is not null) db.IntegrationApps.Add(shared);
        db.IntegrationInstallations.Add(installation);
        await db.SaveChangesAsync();
        return installation;
    }

    public static async Task<IntegrationLinkRequest> LinkRequestAsync(IdentityFixture fixture, IntegrationInstallation installation, string externalUserId)
    {
        var request = new IntegrationLinkRequest
        {
            RequestId = Guid.NewGuid(), TenantId = installation.TenantId, InstallationId = installation.InstallationId, ExternalUserId = externalUserId,
            ExternalDisplayName = "Ada", PromptChannelId = "D" + externalUserId[1..], PromptMessageId = "1.1", CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow + IntegrationLinkRequest.Lifetime
        };
        await using var db = fixture.SystemDb();
        db.IntegrationLinkRequests.Add(request);
        await db.SaveChangesAsync();
        return request;
    }

    /// <summary>Links <paramref name="actor"/>'s account at the member's current credential revision, as link completion does.</summary>
    public static async Task<IntegrationAccountLink> LinkAsync(IdentityFixture fixture, IntegrationInstallation installation, Guid actor, string externalUserId)
    {
        await using var db = fixture.SystemDb();
        var revision = await db.Memberships.IgnoreQueryFilters().Where(x => x.TenantId == installation.TenantId && x.ActorId == actor)
            .Select(x => x.CredentialRevision).SingleAsync();
        var link = new IntegrationAccountLink
        {
            LinkId = Guid.NewGuid(), TenantId = installation.TenantId, InstallationId = installation.InstallationId, ExternalUserId = externalUserId,
            ExternalDisplayName = externalUserId, ActorId = actor, CredentialRevision = revision, CreatedAt = DateTimeOffset.UtcNow
        };
        db.IntegrationAccountLinks.Add(link);
        await db.SaveChangesAsync();
        return link;
    }
}
