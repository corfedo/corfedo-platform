using System.Text.Json.Nodes;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Integrations.Apps;
using Corfedo.Features.Integrations.Installations;
using Corfedo.Features.Integrations.Slack;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Integrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Corfedo.Features.Tests.Integrations;

[Trait("Category", "Integration")]
public sealed class SlackAppTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string SigningSecret = "8f742231b10e8888abcd99yyyzzz85a5", Signing = "0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task A_tenant_app_is_created_from_its_manifest_and_becomes_ready_with_complete_credentials()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();

        var created = (await gateway.InvokeAsync(new CreateSlackAppRequest { Name = "Corfedo Eng", Ingress = SlackAppIngressMode.Http }, Admin(fixture), Ct)).App;
        Assert.Equal((SlackAppKind.Tenant, SlackAppStatus.Draft, 1L), (created.Summary.Kind, created.Summary.Status, created.Summary.Revision));
        var manifest = JsonNode.Parse(created.Manifest!)!;
        var request = $"https://tenant-a.corfedo.test/webhooks/slack/{created.Summary.AppId:N}";
        Assert.Equal(request, created.RequestUrl);
        Assert.Equal(request, (string?)manifest["settings"]!["event_subscriptions"]!["request_url"]);
        Assert.Equal(request, (string?)manifest["settings"]!["interactivity"]!["request_url"]);
        Assert.Equal((false, false, false), ((bool)manifest["settings"]!["socket_mode_enabled"]!, (bool)manifest["settings"]!["org_deploy_enabled"]!,
            (bool)manifest["settings"]!["token_rotation_enabled"]!));
        Assert.Equal(SlackManifest.BotScopes, manifest["oauth_config"]!["scopes"]!["bot"]!.AsArray().Select(x => (string)x!));
        Assert.Equal(SlackManifest.BotEvents, manifest["settings"]!["event_subscriptions"]!["bot_events"]!.AsArray().Select(x => (string)x!));
        Assert.Equal([created.InstallRedirectUrl, created.LinkRedirectUrl], manifest["oauth_config"]!["redirect_urls"]!.AsArray().Select(x => (string)x!));
        Assert.NotNull(manifest["features"]!["agent_view"]!["agent_description"]);

        var socket = (await gateway.InvokeAsync(new CreateSlackAppRequest { Name = "Behind the firewall", Ingress = SlackAppIngressMode.Socket }, Admin(fixture), Ct)).App;
        var socketManifest = JsonNode.Parse(socket.Manifest!)!["settings"]!;
        Assert.Equal((true, null), ((bool)socketManifest["socket_mode_enabled"]!, socketManifest["event_subscriptions"]!["request_url"]));
        Assert.Null(socket.RequestUrl);

        var credentials = new SetSlackAppCredentialsRequest
        {
            AppId = created.Summary.AppId, ExpectedRevision = 1, SlackAppId = "A0TEST", ClientId = "111.222", ClientSecret = "client-secret", SigningSecret = Signing
        };
        foreach (var invalid in new[] { credentials with { SlackAppId = "B0TEST" }, credentials with { ClientId = "abc" }, credentials with { SigningSecret = SigningSecret },
                     credentials with { AppToken = "xoxb-1" } })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(invalid, Admin(fixture), Ct).AsTask())).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(credentials with { SigningSecret = null, AppToken = "xapp-1-A0TEST-1-abc" }, Admin(fixture), Ct).AsTask())).Code);
        var partial = (await gateway.InvokeAsync(credentials with { SigningSecret = null }, Admin(fixture), Ct)).App;
        Assert.Equal((SlackAppStatus.Draft, true, false), (partial.Summary.Status, partial.ClientSecretSet, partial.SigningSecretSet));
        var ready = (await gateway.InvokeAsync(credentials with { ExpectedRevision = 2, ClientSecret = null }, Admin(fixture), Ct)).App;
        Assert.Equal((SlackAppStatus.Ready, 3L, "A0TEST"), (ready.Summary.Status, ready.Summary.Revision, ready.Summary.SlackAppId));
        Assert.Equal(FailureCode.RevisionChanged, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(credentials, Admin(fixture), Ct).AsTask())).Code);
        // A replaced signing secret leaves one verification envelope; the client secret stays in the tenant envelopes.
        await gateway.InvokeAsync(credentials with { ExpectedRevision = 3, ClientSecret = null, SigningSecret = Signing.Replace('0', 'f') }, Admin(fixture), Ct);
        await using (var db = fixture.SystemDb())
        {
            var app = await db.SlackApps.IgnoreQueryFilters().SingleAsync(x => x.AppId == created.Summary.AppId, Ct);
            Assert.Equal(app.SigningSecretId, (await db.VerificationSecrets.IgnoreQueryFilters().SingleAsync(Ct)).SecretId);
            Assert.Equal(SlackAppHandlers.ClientSecretPurpose, (await db.SecretEnvelopes.IgnoreQueryFilters().SingleAsync(x => x.SecretId == app.ClientSecretId, Ct)).Purpose);
            Assert.Equal(new[] { 1L, 2L, 3L, 4L }, await db.ChangeFeed.Where(x => x.Kind == ChangeKind.IntegrationApp && x.Key == app.AppId.ToString("D"))
                .OrderBy(x => x.Id).Select(x => x.Revision).ToArrayAsync(Ct));
            var audits = await db.AuditEvents.IgnoreQueryFilters().Where(x => x.Action == AuditActions.IntegrationAppCredentialsChanged.Name)
                .OrderBy(x => x.CreatedAt).Select(x => x.Detail).ToListAsync(Ct);
            Assert.Equal("{\"fields\": [\"app_id\", \"client_id\", \"client_secret\"]}", audits[0]);
            Assert.DoesNotContain(audits, x => x!.Contains("client-secret") || x.Contains(Signing));
        }

        // Slack's app ID is unique across the deployment.
        var other = (await gateway.InvokeAsync(new CreateSlackAppRequest { Name = "Copy", Ingress = SlackAppIngressMode.Http }, Admin(fixture), Ct)).App;
        Assert.Equal(FailureCode.AlreadyExists, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(credentials with { AppId = other.Summary.AppId }, Admin(fixture), Ct).AsTask())).Code);
        // A member without the Integration administrator role cannot change apps.
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new CreateSlackAppRequest
            { Name = "Mine", Ingress = SlackAppIngressMode.Http }, Trusted(fixture.Authority with { ActorId = fixture.OtherActor, ContinuityId = Guid.NewGuid() }), Ct).AsTask())).Code);
    }

    [Fact]
    public async Task An_apps_check_changes_only_with_its_outcome_and_is_shown_for_its_current_credential()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var app = (await gateway.InvokeAsync(new CreateSlackAppRequest { Name = "Socket", Ingress = SlackAppIngressMode.Socket }, Admin(fixture), Ct)).App.Summary.AppId;
        var credentials = new SetSlackAppCredentialsRequest
        {
            AppId = app, ExpectedRevision = 1, SlackAppId = "A0SOCK", ClientId = "1.2", ClientSecret = "client-secret", AppToken = "xapp-1-A0SOCK-1-abc"
        };
        await gateway.InvokeAsync(credentials, Admin(fixture), Ct);
        Assert.Null((await gateway.InvokeAsync(new GetSlackAppRequest { AppId = app }, Admin(fixture), Ct)).App.Check);
        Guid token;
        await using (var db = fixture.SystemDb()) token = (await db.SlackApps.IgnoreQueryFilters().SingleAsync(x => x.AppId == app, Ct)).AppTokenSecretId!.Value;
        // Whole seconds, since PostgreSQL stores microseconds.
        var t0 = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        async Task<SlackAppCheckView?> RecordAsync(Guid credential, string? failure, TimeSpan at)
        {
            await using (var db = fixture.SystemDb()) await IntegrationAppChecks.RecordAsync(db, app, credential, failure, t0 + at, Ct);
            return (await gateway.InvokeAsync(new GetSlackAppRequest { AppId = app }, Admin(fixture), Ct)).App.Check;
        }

        var failed = await RecordAsync(token, "invalid_auth", TimeSpan.FromSeconds(1));
        Assert.Equal((null, "invalid_auth"), (failed!.SucceededAt, failed.FailureCode));
        // The same outcome again writes nothing; another code is a new failure.
        Assert.Equal(failed.FailedAt, (await RecordAsync(token, "invalid_auth", TimeSpan.FromSeconds(2)))!.FailedAt);
        Assert.Equal("app_mismatch", (await RecordAsync(token, "app_mismatch", TimeSpan.FromSeconds(3)))!.FailureCode);
        var connected = await RecordAsync(token, null, TimeSpan.FromSeconds(4));
        Assert.Equal((t0 + TimeSpan.FromSeconds(4), t0 + TimeSpan.FromSeconds(3), "app_mismatch"), (connected!.SucceededAt, connected.FailedAt, connected.FailureCode));
        Assert.Equal(connected.SucceededAt, (await RecordAsync(token, null, TimeSpan.FromSeconds(5)))!.SucceededAt);
        // A check of another credential starts the row over, and is not shown while the app's credential differs.
        Assert.Null(await RecordAsync(Guid.NewGuid(), null, TimeSpan.FromSeconds(6)));
        var renewed = await RecordAsync(token, "invalid_auth", TimeSpan.FromSeconds(7));
        Assert.Equal((null, t0 + TimeSpan.FromSeconds(7)), (renewed!.SucceededAt, renewed.FailedAt));
    }

    [Fact]
    public async Task Disabling_an_app_stops_its_installations_work_and_enabling_restores_it()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var app = (await gateway.InvokeAsync(new CreateSlackAppRequest { Name = "Corfedo", Ingress = SlackAppIngressMode.Http }, Admin(fixture), Ct)).App;
        await gateway.InvokeAsync(new SetSlackAppCredentialsRequest
        {
            AppId = app.Summary.AppId, ExpectedRevision = 1, SlackAppId = "A0TEST", ClientId = "111.222", ClientSecret = "client-secret", SigningSecret = Signing
        }, Admin(fixture), Ct);
        var installation = await IntegrationTestData.InstallAsync(fixture, app: app.Summary.AppId);

        var disabled = (await gateway.InvokeAsync(new SetSlackAppEnabledRequest { AppId = app.Summary.AppId, ExpectedRevision = 2, Enabled = false }, Admin(fixture), Ct)).App;
        Assert.Equal(SlackAppStatus.Disabled, disabled.Summary.Status);
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new SetSlackAppCredentialsRequest
            { AppId = app.Summary.AppId, ExpectedRevision = 3, SlackAppId = "A0TEST", ClientId = "111.222" }, Admin(fixture), Ct).AsTask())).Code);
        await using (var db = fixture.SystemDb())
        {
            var revocations = await Corfedo.Testing.Hosting.Events.EventJobs.PublishedAsync(db, Corfedo.Ai.Runs.AiSubscriptions.InstallationRevoked, Ct);
            Assert.Equal(1, revocations);
            Assert.Equal(installation.InstallationId, (await db.IntegrationInstallations.IgnoreQueryFilters().SingleAsync(Ct)).InstallationId);
        }
        var enabled = (await gateway.InvokeAsync(new SetSlackAppEnabledRequest { AppId = app.Summary.AppId, ExpectedRevision = 3, Enabled = true }, Admin(fixture), Ct)).App;
        Assert.Equal((SlackAppStatus.Ready, 4L), (enabled.Summary.Status, enabled.Summary.Revision));
        // Disabling and enabling each advance the installation's revision, since its eligibility follows the app's.
        await using (var db = fixture.SystemDb())
            Assert.Equal(new[] { 2L, 3L }, await db.ChangeFeed.Where(x => x.Kind == ChangeKind.IntegrationInstallation
                && x.Key == installation.InstallationId.ToString("D")).OrderBy(x => x.Id).Select(x => x.Revision).ToArrayAsync(Ct));

        // A draft is disabled with its partial credentials and returns to Draft.
        var draft = (await gateway.InvokeAsync(new CreateSlackAppRequest { Name = "Draft", Ingress = SlackAppIngressMode.Http }, Admin(fixture), Ct)).App;
        Assert.Equal(SlackAppStatus.Disabled, (await gateway.InvokeAsync(new SetSlackAppEnabledRequest
            { AppId = draft.Summary.AppId, ExpectedRevision = 1, Enabled = false }, Admin(fixture), Ct)).App.Summary.Status);
        Assert.Equal(SlackAppStatus.Draft, (await gateway.InvokeAsync(new SetSlackAppEnabledRequest
            { AppId = draft.Summary.AppId, ExpectedRevision = 2, Enabled = true }, Admin(fixture), Ct)).App.Summary.Status);
    }

    [Fact]
    public async Task An_app_no_integration_used_is_removed_with_its_secrets_and_pending_installs()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var app = (await gateway.InvokeAsync(new CreateSlackAppRequest { Name = "Corfedo", Ingress = SlackAppIngressMode.Http }, Admin(fixture), Ct)).App.Summary.AppId;
        await gateway.InvokeAsync(new SetSlackAppCredentialsRequest
        {
            AppId = app, ExpectedRevision = 1, SlackAppId = "A0TEST", ClientId = "111.222", ClientSecret = "client-secret", SigningSecret = Signing
        }, Admin(fixture), Ct);
        await gateway.InvokeAsync(new StartSlackInstallRequest { AppId = app }, Admin(fixture), Ct);
        var used = (await gateway.InvokeAsync(new CreateSlackAppRequest { Name = "Used", Ingress = SlackAppIngressMode.Http }, Admin(fixture), Ct)).App.Summary.AppId;
        var installation = await IntegrationTestData.InstallAsync(fixture, app: used);
        Guid?[] secrets;
        await using (var db = fixture.SystemDb())
        {
            var slack = await db.SlackApps.IgnoreQueryFilters().SingleAsync(x => x.AppId == app, Ct);
            secrets = [slack.ClientSecretId, slack.SigningSecretId];
        }

        Assert.Equal(FailureCode.RevisionChanged, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(new RemoveSlackAppRequest { AppId = app, ExpectedRevision = 1 }, Admin(fixture), Ct).AsTask())).Code);
        Assert.Equal(app, (await gateway.InvokeAsync(new RemoveSlackAppRequest { AppId = app, ExpectedRevision = 2 }, Admin(fixture), Ct)).AppId);
        await using (var db = fixture.SystemDb())
        {
            Assert.False(await db.IntegrationApps.IgnoreQueryFilters().AnyAsync(x => x.AppId == app, Ct));
            Assert.False(await db.SlackApps.IgnoreQueryFilters().AnyAsync(x => x.AppId == app, Ct));
            Assert.False(await db.IntegrationPendingInstalls.IgnoreQueryFilters().AnyAsync(x => x.AppId == app, Ct));
            Assert.False(await db.SecretEnvelopes.IgnoreQueryFilters().AnyAsync(x => secrets.Contains(x.SecretId), Ct));
            Assert.False(await db.VerificationSecrets.IgnoreQueryFilters().AnyAsync(x => secrets.Contains(x.SecretId), Ct));
            // The removal is announced, so the ingress snapshots drop the app and its signing secret.
            Assert.Equal(3, await db.ChangeFeed.Where(x => x.Kind == ChangeKind.IntegrationApp && x.Key == app.ToString("D")).MaxAsync(x => x.Revision, Ct));
            Assert.Equal(1, await db.AuditEvents.IgnoreQueryFilters().CountAsync(x => x.Action == AuditActions.IntegrationAppRemoved.Name, Ct));
        }
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(new RemoveSlackAppRequest { AppId = app, ExpectedRevision = 3 }, Admin(fixture), Ct).AsTask())).Code);

        // An app an integration uses, or used before it was removed, stays.
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(new RemoveSlackAppRequest { AppId = used, ExpectedRevision = 1 }, Admin(fixture), Ct).AsTask())).Code);
        await using (var db = fixture.SystemDb())
            await db.IntegrationInstallations.IgnoreQueryFilters().Where(x => x.InstallationId == installation.InstallationId)
                .ExecuteUpdateAsync(x => x.SetProperty(i => i.State, Corfedo.Data.Entities.Integrations.IntegrationInstallationState.Uninstalled)
                    .SetProperty(i => i.UninstalledAt, DateTimeOffset.UtcNow), Ct);
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(new RemoveSlackAppRequest { AppId = used, ExpectedRevision = 1 }, Admin(fixture), Ct).AsTask())).Code);
    }

    [Fact]
    public async Task Deployment_apps_follow_configuration_and_are_listed_to_every_tenant()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var directory = Directory.CreateTempSubdirectory("corfedo-slack-");
        try
        {
            var secret = Path.Combine(directory.FullName, "client-secret");
            await File.WriteAllTextAsync(secret, "hosted-secret\n", Ct);
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Integrations:Slack:Apps:0:SlackAppId"] = "A0HOSTED", ["Integrations:Slack:Apps:0:ClientId"] = "1.2",
                ["Integrations:Slack:Apps:0:ClientSecretFile"] = secret, ["Integrations:Slack:Apps:0:Name"] = "Corfedo"
            }).Build();
            var apps = SlackDeploymentApps.Load(configuration, [SlackSecretShare.ClientSecrets]);
            var hosted = Assert.Single(apps.All);
            Assert.Equal(("hosted-secret", null, SlackDeploymentApp.IdOf("A0HOSTED")), (hosted.ClientSecret, hosted.SigningSecret, hosted.AppId));
            Assert.Throws<InvalidOperationException>(() => SlackDeploymentApps.Load(configuration, [SlackSecretShare.ClientSecrets, SlackSecretShare.SigningSecrets]));

            await new SlackDeploymentAppRows(apps, host.Services.GetRequiredService<OperationInvoker>(), NullLogger<SlackDeploymentAppRows>.Instance).StartedAsync(Ct);
            await new SlackDeploymentAppRows(apps, host.Services.GetRequiredService<OperationInvoker>(), NullLogger<SlackDeploymentAppRows>.Instance).StartedAsync(Ct);
            var listed = Assert.Single((await gateway.InvokeAsync(new ListSlackAppsRequest(), Admin(fixture), Ct)).Apps);
            Assert.Equal((hosted.AppId, SlackAppKind.Deployment, SlackAppStatus.Ready, 1L), (listed.AppId, listed.Kind, listed.Status, listed.Revision));
            var detail = (await gateway.InvokeAsync(new GetSlackAppRequest { AppId = hosted.AppId }, Admin(fixture), Ct)).App;
            Assert.Null(detail.Manifest);
            Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new SetSlackAppEnabledRequest
                { AppId = hosted.AppId, ExpectedRevision = 1, Enabled = false }, Admin(fixture), Ct).AsTask())).Code);

            // An app removed from configuration is disabled, no longer offered, and its installations' runs are cancelled.
            var active = await IntegrationTestData.InstallAsync(fixture, app: hosted.AppId);
            var uninstalled = await IntegrationTestData.InstallAsync(fixture, app: hosted.AppId,
                state: Corfedo.Data.Entities.Integrations.IntegrationInstallationState.Uninstalled);
            var elsewhere = await IntegrationTestData.InstallAsync(fixture, app: hosted.AppId, tenant: fixture.OtherTenant);
            await new SlackDeploymentAppRows(new([]), host.Services.GetRequiredService<OperationInvoker>(), NullLogger<SlackDeploymentAppRows>.Instance).StartedAsync(Ct);
            Assert.Empty((await gateway.InvokeAsync(new ListSlackAppsRequest(), Admin(fixture), Ct)).Apps);
            await using var db = fixture.SystemDb();
            Assert.Equal(new[] { 1L, 2L }, await db.ChangeFeed.Where(x => x.Kind == ChangeKind.IntegrationApp && x.TenantId == null).OrderBy(x => x.Id)
                .Select(x => x.Revision).ToArrayAsync(Ct));
            // One revocation in each workspace: the uninstalled installation is not eligible either way and keeps its revision.
            var revocations = await Corfedo.Testing.Hosting.Events.EventJobs.PublishedAsync(db, Corfedo.Ai.Runs.AiSubscriptions.InstallationRevoked, Ct);
            Assert.Equal(2, revocations);

            // Configuring the app again restores it and advances its installation's revision again.
            await new SlackDeploymentAppRows(apps, host.Services.GetRequiredService<OperationInvoker>(), NullLogger<SlackDeploymentAppRows>.Instance).StartedAsync(Ct);
            Assert.Equal(SlackAppStatus.Ready, Assert.Single((await gateway.InvokeAsync(new ListSlackAppsRequest(), Admin(fixture), Ct)).Apps).Status);
            var revisions = await db.IntegrationInstallations.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(x => x.InstallationId, x => x.Revision, Ct);
            Assert.Equal((3L, 1L, 3L), (revisions[active.InstallationId], revisions[uninstalled.InstallationId], revisions[elsewhere.InstallationId]));
        }
        finally { directory.Delete(recursive: true); }
    }

    // A context bound to a workspace advances only that workspace's installations of an app, even if another workspace has one.
    [Fact]
    public async Task Advancing_an_app_in_a_bound_context_leaves_other_workspaces_installations_unchanged()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var app = await IntegrationTestData.AppAsync(fixture);
        var own = await IntegrationTestData.InstallAsync(fixture, app: app.AppId);
        var other = await IntegrationTestData.InstallAsync(fixture, app: app.AppId, tenant: fixture.OtherTenant);
        await using (var db = fixture.TenantDb())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            var revoked = await InstallationWriteHandlers.AdvanceAppAsync(db, app.AppId, Ct);
            await db.SaveChangesAsync(Ct);
            await transaction.CommitAsync(Ct);
            Assert.Equal(own.InstallationId, Assert.Single(revoked).InstallationId);
        }
        await using var check = fixture.SystemDb();
        var revisions = await check.IntegrationInstallations.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(x => x.InstallationId, x => x.Revision, Ct);
        Assert.Equal((2L, 1L), (revisions[own.InstallationId], revisions[other.InstallationId]));
        Assert.Equal([own.InstallationId.ToString("D")], await check.ChangeFeed.Where(x => x.Kind == ChangeKind.IntegrationInstallation)
            .Select(x => x.Key).ToArrayAsync(Ct));
    }

    private static TrustedInvocation Admin(IdentityFixture fixture) => Trusted(fixture.Authority);
    private static TrustedInvocation Trusted(Corfedo.Contracts.Execution.InvocationAuthority caller) => new(AccessTransport.TestSender(), caller);

    private static async Task<IHost> StartAsync(IdentityFixture fixture)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway);
        await host.StartAsync(Ct);
        return host;
    }
}
