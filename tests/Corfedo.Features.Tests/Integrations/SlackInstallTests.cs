using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Integrations.Slack;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Integrations;
using Corfedo.Testing.Slack;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using FakeInstallGrant = Corfedo.Testing.Slack.SlackInstallGrant;
using SelectionMode = Corfedo.Contracts.Integrations.IntegrationSelectionMode;
using SlackWebApiComponent = Corfedo.Features.Integrations.Slack.Composition.SlackWebApi;

namespace Corfedo.Features.Tests.Integrations;

[Trait("Category", "Integration")]
public sealed class SlackInstallTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string SlackAppId = "A0TEST", ClientId = "111.222", ClientSecret = "client-secret", Signing = "0123456789abcdef0123456789abcdef";
    private const string Scopes = "assistant:write,chat:write,im:history,app_mentions:read,files:write,users:read,channels:read,groups:read";
    private const string Redirect = "https://tenant-a.corfedo.test/integrations/slack/install/callback";

    [Fact]
    public async Task An_install_creates_an_active_installation_from_the_session_that_started_it_once()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var app = await TenantAppAsync(gateway, fixture);
        slack.AddOAuthClient(new SlackOAuthClient(SlackAppId, ClientId, ClientSecret));
        slack.AddInstallGrant(new FakeInstallGrant("code-1", ClientId, Bot("T0ACME"), Scopes, "U0ADMIN", Redirect));

        var started = await gateway.InvokeAsync(new StartSlackInstallRequest { AppId = app }, Admin(fixture), Ct);
        Assert.Equal($"https://slack.com/oauth/v2/authorize?client_id={ClientId}&scope={Uri.EscapeDataString(Scopes)}"
            + $"&state={started.PendingInstallId:D}&redirect_uri={Uri.EscapeDataString(Redirect)}", started.AuthorizationUrl);
        var complete = new CompleteSlackInstallRequest { PendingInstallId = started.PendingInstallId, Code = "code-1" };
        // Another session of the administrator neither completes the install nor uses it up.
        Assert.Equal(SlackInstallOutcome.OtherSession,
            (await gateway.InvokeAsync(complete, Trusted(fixture.Authority with { ContinuityId = Guid.NewGuid() }), Ct)).Outcome);
        Assert.Empty(slack.CallsTo("oauth.v2.access"));

        var installed = await gateway.InvokeAsync(complete, Admin(fixture), Ct);
        Assert.Equal(SlackInstallOutcome.Installed, installed.Outcome);
        Assert.Equal(SlackInstallOutcome.Expired, (await gateway.InvokeAsync(complete, Admin(fixture), Ct)).Outcome);
        Assert.Single(slack.CallsTo("oauth.v2.access"));
        // Reconnecting opens the integration's own workspace in Slack.
        var reconnect = await gateway.InvokeAsync(new StartSlackInstallRequest { AppId = app, InstallationId = installed.InstallationId }, Admin(fixture), Ct);
        Assert.EndsWith("&team=T0ACME", reconnect.AuthorizationUrl);
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(
            new StartSlackInstallRequest { AppId = app, InstallationId = Guid.NewGuid() }, Admin(fixture), Ct).AsTask())).Code);
        Assert.Equal("xoxb-T0ACME", Assert.Single(slack.CallsTo("auth.test")).Token);

        await using (var db = fixture.SystemDb())
        {
            var installation = await db.IntegrationInstallations.IgnoreQueryFilters().SingleAsync(Ct);
            Assert.Equal((installed.InstallationId, fixture.Tenant, app, "T0ACME", "Acme", "U0BOT", IntegrationInstallationState.Active, fixture.Actor),
                ((Guid?)installation.InstallationId, installation.TenantId, installation.AppId, installation.ExternalWorkspaceId, installation.ExternalWorkspaceName,
                    installation.BotUserId, installation.State, installation.InstalledByActorId));
            Assert.Equal(Scopes.Split(','), installation.Scopes);
            await using var tenantDb = fixture.TenantDb();
            var secrets = new SecretStorage(tenantDb, host.Services.GetRequiredService<SecretEncryption>());
            Assert.Equal("xoxb-T0ACME", Encoding.UTF8.GetString(await secrets.ReadTenantAsync(installation.CredentialSecretId!.Value,
                SlackInstallHandlers.BotTokenPurpose, Ct)));
            Assert.Equal(1, await db.AuditEvents.IgnoreQueryFilters().CountAsync(x => x.Action == AuditActions.IntegrationInstalled.Name, Ct));
            Assert.True(await db.ChangeFeed.AnyAsync(x => x.Kind == ChangeKind.IntegrationInstallation && x.Key == installation.InstallationId.ToString("D"), Ct));
        }

        // An expired pending install is not exchanged.
        var late = await gateway.InvokeAsync(new StartSlackInstallRequest { AppId = app }, Admin(fixture), Ct);
        await using (var db = fixture.SystemDb())
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE channels.integration_pending_installs SET "CreatedAt" = now() - interval '20 minutes', "ExpiresAt" = now() - interval '10 minutes'
                WHERE "PendingId" = {late.PendingInstallId}
                """, Ct);
        Assert.Equal(SlackInstallOutcome.Expired,
            (await gateway.InvokeAsync(new CompleteSlackInstallRequest { PendingInstallId = late.PendingInstallId, Code = "code-2" }, Admin(fixture), Ct)).Outcome);
        Assert.Equal(SlackInstallOutcome.Expired,
            (await gateway.InvokeAsync(new CompleteSlackInstallRequest { PendingInstallId = Guid.NewGuid(), Code = "code-2" }, Admin(fixture), Ct)).Outcome);
        Assert.Single(slack.CallsTo("oauth.v2.access"));
        // A draft app cannot be installed, and a member without the Integration administrator role cannot install.
        var draft = (await gateway.InvokeAsync(new CreateSlackAppRequest { Name = "Draft", Ingress = SlackAppIngressMode.Http }, Admin(fixture), Ct)).App.Summary.AppId;
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(new StartSlackInstallRequest { AppId = draft }, Admin(fixture), Ct).AsTask())).Code);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new StartSlackInstallRequest { AppId = app },
            Trusted(fixture.Authority with { ActorId = fixture.OtherActor, ContinuityId = Guid.NewGuid() }), Ct).AsTask())).Code);
    }

    [Fact]
    public async Task Slack_responses_for_another_app_without_the_scopes_or_for_an_organisation_are_rejected_without_storing_the_token()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var app = await TenantAppAsync(gateway, fixture);
        slack.AddInstallGrant(new FakeInstallGrant("other-app", ClientId, Bot("T0ONE"), Scopes, "U0ADMIN"));
        slack.AddInstallGrant(new FakeInstallGrant("few-scopes", ClientId, Bot("T0TWO"), "chat:write,im:history", "U0ADMIN"));
        slack.AddInstallGrant(new FakeInstallGrant("organisation", ClientId, Bot("T0THREE"), Scopes, "U0ADMIN", EnterpriseId: "E0ORG", IsEnterpriseInstall: true));
        slack.AddInstallGrant(new FakeInstallGrant("token-check", ClientId, Bot("T0FOUR"), Scopes, "U0ADMIN"));

        async Task<CompleteSlackInstallResponse> CompleteAsync(string code)
        {
            var started = await gateway.InvokeAsync(new StartSlackInstallRequest { AppId = app }, Admin(fixture), Ct);
            return await gateway.InvokeAsync(new CompleteSlackInstallRequest { PendingInstallId = started.PendingInstallId, Code = code }, Admin(fixture), Ct);
        }
        async Task<SlackInstallOutcome> InstallAsync(string code) => (await CompleteAsync(code)).Outcome;

        // Slack names the app of the OAuth client in its response.
        slack.AddOAuthClient(new SlackOAuthClient("A0OTHER", ClientId, ClientSecret));
        Assert.Equal(SlackInstallOutcome.AppMismatch, await InstallAsync("other-app"));
        slack.AddOAuthClient(new SlackOAuthClient(SlackAppId, ClientId, ClientSecret));
        Assert.Equal(SlackInstallOutcome.ScopeMissing, await InstallAsync("few-scopes"));
        Assert.Equal(SlackInstallOutcome.EnterpriseInstall, await InstallAsync("organisation"));
        slack.Inject("auth.test", SlackFault.Error("invalid_auth"));
        // A Slack refusal carries Slack's code, so the page can say what to do.
        var refused = await CompleteAsync("token-check");
        Assert.Equal((SlackInstallOutcome.SlackError, "invalid_auth"), (refused.Outcome, refused.SlackErrorCode));
        refused = await CompleteAsync("unknown-code");
        Assert.Equal((SlackInstallOutcome.SlackError, "invalid_code"), (refused.Outcome, refused.SlackErrorCode));
        Assert.Equal(5, slack.CallsTo("oauth.v2.access").Count);

        await using var db = fixture.SystemDb();
        Assert.False(await db.IntegrationInstallations.IgnoreQueryFilters().AnyAsync(Ct));
        Assert.False(await db.SecretEnvelopes.IgnoreQueryFilters().AnyAsync(x => x.Purpose == SlackInstallHandlers.BotTokenPurpose, Ct));
    }

    [Fact]
    public async Task A_gateway_start_without_a_deployment_app_disables_it_and_revokes_its_installations()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        var app = SlackDeploymentApp.IdOf("A0HOSTED");
        var deployment = new SlackDeploymentApps([new SlackDeploymentApp
        {
            AppId = app, SlackAppId = "A0HOSTED", Name = "Corfedo", ClientId = "9.9", ClientSecret = "hosted-secret"
        }]);
        using (var configured = await StartAsync(fixture, slack, deployment)) await configured.StopAsync(Ct);
        await IntegrationTestData.InstallAsync(fixture, app: app);

        // The start reconciles the rows once Corfedo Work has started, so the revocation is published and the start succeeds.
        using var host = await StartAsync(fixture, slack);
        await using var db = fixture.SystemDb();
        Assert.Equal(IntegrationAppState.Disabled, await db.IntegrationApps.IgnoreQueryFilters().Where(x => x.AppId == app).Select(x => x.State).SingleAsync(Ct));
        var revocations = await Corfedo.Testing.Hosting.Events.EventJobs.PublishedAsync(db, Corfedo.Ai.Runs.AiSubscriptions.InstallationRevoked, Ct);
        Assert.Equal(1, revocations);
    }

    [Fact]
    public async Task A_workspace_stays_with_the_tenant_of_its_first_installation_of_a_deployment_app_after_uninstall()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using (var db = fixture.SystemDb())
        {
            (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.OtherTenant && x.ActorId == fixture.Actor, Ct)).Role =
                MembershipRole.Administrator;
            await db.SaveChangesAsync(Ct);
        }
        await using var slack = await SlackFake.StartAsync();
        var deployment = new SlackDeploymentApps([new SlackDeploymentApp
        {
            AppId = SlackDeploymentApp.IdOf("A0HOSTED"), SlackAppId = "A0HOSTED", Name = "Corfedo", ClientId = "9.9", ClientSecret = "hosted-secret"
        }]);
        using var host = await StartAsync(fixture, slack, deployment);
        await new SlackDeploymentAppRows(deployment, host.Services.GetRequiredService<OperationInvoker>(),
            NullLogger<SlackDeploymentAppRows>.Instance).StartedAsync(Ct);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        slack.AddOAuthClient(new SlackOAuthClient("A0HOSTED", "9.9", "hosted-secret"));
        var tenantA = Admin(fixture);
        var tenantB = Trusted(fixture.Authority with { TenantId = fixture.OtherTenant });
        var appId = deployment.All.Single().AppId;

        async Task<CompleteSlackInstallResponse> InstallAsync(TrustedInvocation caller, string code, string team)
        {
            slack.AddInstallGrant(new FakeInstallGrant(code, "9.9", Bot(team, "A0HOSTED"), Scopes, "U0ADMIN"));
            var started = await gateway.InvokeAsync(new StartSlackInstallRequest { AppId = appId }, caller, Ct);
            return await gateway.InvokeAsync(new CompleteSlackInstallRequest { PendingInstallId = started.PendingInstallId, Code = code }, caller, Ct);
        }

        // A deployment app returns through the finder host, with the workspace in the state.
        var pending = await gateway.InvokeAsync(new StartSlackInstallRequest { AppId = appId }, tenantA, Ct);
        Assert.Contains($"&state=tenant-a.{pending.PendingInstallId:D}&redirect_uri={Uri.EscapeDataString("https://app.corfedo.test/integrations/slack/install/callback")}",
            pending.AuthorizationUrl);
        var first = await InstallAsync(tenantA, "a-acme", "T0ACME");
        Assert.Equal(SlackInstallOutcome.Installed, first.Outcome);
        Assert.Equal(SlackInstallOutcome.WorkspaceBoundToAnotherTenant, (await InstallAsync(tenantB, "b-acme", "T0ACME")).Outcome);
        // The deployment app installs into another workspace of another tenant.
        Assert.Equal(SlackInstallOutcome.Installed, (await InstallAsync(tenantB, "b-other", "T0OTHER")).Outcome);

        var detail = await gateway.InvokeAsync(new GetIntegrationInstallationRequest { InstallationId = first.InstallationId!.Value }, tenantA, Ct);
        await gateway.InvokeAsync(new UninstallIntegrationInstallationRequest
            { InstallationId = first.InstallationId.Value, ExpectedRevision = detail.Installation.Summary.Revision }, tenantA, Ct);
        Assert.Equal(SlackInstallOutcome.WorkspaceBoundToAnotherTenant, (await InstallAsync(tenantB, "b-acme-again", "T0ACME")).Outcome);
        // A new install after uninstall creates a new installation of the same tenant.
        var again = await InstallAsync(tenantA, "a-acme-again", "T0ACME");
        Assert.Equal(SlackInstallOutcome.Installed, again.Outcome);
        Assert.NotEqual(first.InstallationId, again.InstallationId);

        await using var check = fixture.SystemDb();
        var states = await check.IntegrationInstallations.IgnoreQueryFilters().Where(x => x.ExternalWorkspaceId == "T0ACME")
            .OrderBy(x => x.InstalledAt).Select(x => new { x.TenantId, x.State }).ToListAsync(Ct);
        Assert.Equal([(fixture.Tenant, IntegrationInstallationState.Uninstalled), (fixture.Tenant, IntegrationInstallationState.Active)],
            states.Select(x => (x.TenantId, x.State)));
        // A refused install keeps no token: the other tenant holds only the token of its installation in the other workspace.
        Assert.Equal(1, await check.SecretEnvelopes.IgnoreQueryFilters()
            .CountAsync(x => x.TenantId == fixture.OtherTenant && x.Purpose == SlackInstallHandlers.BotTokenPurpose, Ct));
    }

    [Fact]
    public async Task A_reinstall_returns_the_installation_to_active_with_its_links_and_replaces_the_token()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var app = await TenantAppAsync(gateway, fixture);
        slack.AddOAuthClient(new SlackOAuthClient(SlackAppId, ClientId, ClientSecret));

        async Task<CompleteSlackInstallResponse> InstallAsync(string code, SlackBotToken bot)
        {
            slack.AddInstallGrant(new FakeInstallGrant(code, ClientId, bot, Scopes, "U0ADMIN"));
            var started = await gateway.InvokeAsync(new StartSlackInstallRequest { AppId = app }, Admin(fixture), Ct);
            return await gateway.InvokeAsync(new CompleteSlackInstallRequest { PendingInstallId = started.PendingInstallId, Code = code }, Admin(fixture), Ct);
        }

        var first = (await InstallAsync("first", Bot("T0ACME"))).InstallationId!.Value;
        Guid firstToken;
        await using (var db = fixture.SystemDb())
        {
            var installation = await db.IntegrationInstallations.IgnoreQueryFilters().SingleAsync(Ct);
            firstToken = installation.CredentialSecretId!.Value;
            await IntegrationTestData.LinkAsync(fixture, installation, fixture.Actor, "U0ADA");
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE channels.integration_installations SET \"State\" = {(int)IntegrationInstallationState.ReauthorizationRequired} WHERE \"InstallationId\" = {first}", Ct);
        }

        var reinstalled = await InstallAsync("second", Bot("T0ACME") with { Token = "xoxb-T0ACME-2" });
        Assert.Equal((SlackInstallOutcome.Installed, first), (reinstalled.Outcome, reinstalled.InstallationId!.Value));
        await using (var db = fixture.SystemDb())
        {
            var installation = await db.IntegrationInstallations.IgnoreQueryFilters().SingleAsync(Ct);
            Assert.Equal((IntegrationInstallationState.Active, 2L), (installation.State, installation.Revision));
            Assert.True(await db.IntegrationAccountLinks.IgnoreQueryFilters().AnyAsync(x => x.InstallationId == first, Ct));
            Assert.False(await db.SecretEnvelopes.IgnoreQueryFilters().AnyAsync(x => x.SecretId == firstToken, Ct));
            await using var tenantDb = fixture.TenantDb();
            var secrets = new SecretStorage(tenantDb, host.Services.GetRequiredService<SecretEncryption>());
            Assert.Equal("xoxb-T0ACME-2", Encoding.UTF8.GetString(await secrets.ReadTenantAsync(installation.CredentialSecretId!.Value,
                SlackInstallHandlers.BotTokenPurpose, Ct)));
            Assert.Equal(1, await db.AuditEvents.IgnoreQueryFilters().CountAsync(x => x.Action == AuditActions.IntegrationReinstalled.Name, Ct));
        }

        // A suspension stays an administrator's decision.
        var detail = await gateway.InvokeAsync(new GetIntegrationInstallationRequest { InstallationId = first }, Admin(fixture), Ct);
        await gateway.InvokeAsync(new SuspendIntegrationInstallationRequest { InstallationId = first, ExpectedRevision = detail.Installation.Summary.Revision }, Admin(fixture), Ct);
        Assert.Equal(SlackInstallOutcome.Installed, (await InstallAsync("third", Bot("T0ACME"))).Outcome);
        Assert.Equal(IntegrationInstallationStatus.Suspended,
            (await gateway.InvokeAsync(new GetIntegrationInstallationRequest { InstallationId = first }, Admin(fixture), Ct)).Installation.Summary.Status);
    }

    [Fact]
    public async Task A_new_installation_starts_with_the_settings_chosen_at_install_and_a_reinstall_keeps_its_own()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var app = await TenantAppAsync(gateway, fixture);
        slack.AddOAuthClient(new SlackOAuthClient(SlackAppId, ClientId, ClientSecret));
        Guid profile = Guid.NewGuid(), deleted = Guid.NewGuid();
        await using (var db = fixture.TenantDb())
        {
            db.AgentProfiles.AddRange(new AgentProfile { ProfileId = profile, TenantId = fixture.Tenant, Name = "Answers", CreatedAt = DateTimeOffset.UtcNow },
                new AgentProfile { ProfileId = deleted, TenantId = fixture.Tenant, Name = "Old", IsDeleted = true, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        var repository = await CatalogTestData.AddRepositoryAsync(fixture, external: "1");
        SlackInstallSettings Settings(Guid id, params long[] repositories) =>
            new() { ProfileId = id, Selection = new() { Mode = SelectionMode.Only, RepositoryIds = repositories } };

        async Task<CompleteSlackInstallResponse> InstallAsync(string code, SlackInstallSettings? settings)
        {
            slack.AddInstallGrant(new FakeInstallGrant(code, ClientId, Bot("T0ACME"), Scopes, "U0ADMIN"));
            var started = await gateway.InvokeAsync(new StartSlackInstallRequest { AppId = app, Settings = settings }, Admin(fixture), Ct);
            return await gateway.InvokeAsync(new CompleteSlackInstallRequest { PendingInstallId = started.PendingInstallId, Code = code }, Admin(fixture), Ct);
        }

        // Settings are checked as an installation change checks them: a deleted profile and a repository the caller cannot see are refused.
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(
            new StartSlackInstallRequest { AppId = app, Settings = Settings(deleted, repository) }, Admin(fixture), Ct).AsTask())).Code);
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(
            new StartSlackInstallRequest { AppId = app, Settings = Settings(profile, repository + 1000) }, Admin(fixture), Ct).AsTask())).Code);

        var installed = (await InstallAsync("first", Settings(profile, repository))).InstallationId!.Value;
        var detail = (await gateway.InvokeAsync(new GetIntegrationInstallationRequest { InstallationId = installed }, Admin(fixture), Ct)).Installation;
        Assert.Equal((profile, SelectionMode.Only), (detail.Profile!.ProfileId, detail.Selection.Mode));
        Assert.Equal([repository], detail.Selection.RepositoryIds);

        await gateway.InvokeAsync(new ChangeIntegrationInstallationRequest { InstallationId = installed, ExpectedRevision = detail.Summary.Revision,
            ProfileId = profile, Selection = new() { Mode = SelectionMode.All } }, Admin(fixture), Ct);
        // A reinstall keeps the installation's own settings.
        var again = await InstallAsync("second", Settings(profile, repository));
        Assert.Equal((SlackInstallOutcome.Installed, installed), (again.Outcome, again.InstallationId!.Value));
        detail = (await gateway.InvokeAsync(new GetIntegrationInstallationRequest { InstallationId = installed }, Admin(fixture), Ct)).Installation;
        Assert.Equal((profile, SelectionMode.All), (detail.Profile!.ProfileId, detail.Selection.Mode));

        // Without settings a new installation starts with no profile and all repositories.
        await gateway.InvokeAsync(new UninstallIntegrationInstallationRequest { InstallationId = installed, ExpectedRevision = detail.Summary.Revision }, Admin(fixture), Ct);
        var bare = (await InstallAsync("third", null)).InstallationId!.Value;
        detail = (await gateway.InvokeAsync(new GetIntegrationInstallationRequest { InstallationId = bare }, Admin(fixture), Ct)).Installation;
        Assert.Equal((null, SelectionMode.All), (detail.Profile, detail.Selection.Mode));
    }

    private static SlackBotToken Bot(string team, string app = SlackAppId) => new("xoxb-" + team, app, team, "U0BOT", "B0BOT", "Acme");

    private static async Task<Guid> TenantAppAsync(OperationInvoker gateway, IdentityFixture fixture)
    {
        var app = (await gateway.InvokeAsync(new CreateSlackAppRequest { Name = "Corfedo", Ingress = SlackAppIngressMode.Http }, Admin(fixture), Ct)).App;
        await gateway.InvokeAsync(new SetSlackAppCredentialsRequest
        {
            AppId = app.Summary.AppId, ExpectedRevision = 1, SlackAppId = SlackAppId, ClientId = ClientId, ClientSecret = ClientSecret, SigningSecret = Signing
        }, Admin(fixture), Ct);
        return app.Summary.AppId;
    }

    private static TrustedInvocation Admin(IdentityFixture fixture) => Trusted(fixture.Authority);
    private static TrustedInvocation Trusted(InvocationAuthority caller) => new(AccessTransport.TestSender(), caller);

    private static async Task<IHost> StartAsync(IdentityFixture fixture, SlackFake slack, SlackDeploymentApps? deployment = null)
    {
        var files = new ProfileFiles();
        var configuration = new Dictionary<string, string?>();
        foreach (var (app, index) in (deployment?.All ?? []).Select((app, index) => (app, index)))
        {
            var secret = Path.Combine(files.Directory, $"slack-{index}.secret");
            File.WriteAllText(secret, app.ClientSecret);
            configuration[$"Integrations:Slack:Apps:{index}:SlackAppId"] = app.SlackAppId;
            configuration[$"Integrations:Slack:Apps:{index}:Name"] = app.Name;
            configuration[$"Integrations:Slack:Apps:{index}:ClientId"] = app.ClientId;
            configuration[$"Integrations:Slack:Apps:{index}:ClientSecretFile"] = secret;
        }
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway, configuration: configuration, files: files,
            overrides: builder => builder.RouteHttpClient<SlackWebApiComponent, SlackWebApi>(slack.CreateHttpHandler));
        await host.StartAsync(Ct);
        return host;
    }
}
