using System.Web;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Teams;
using Corfedo.Features.Integrations.Teams.Binding;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Teams;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using static Corfedo.Features.Tests.Integrations.Teams.TeamsTestHost;

namespace Corfedo.Features.Tests.Integrations.Teams;

[Trait("Category", "Integration")]
public sealed class TeamsBindingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_direct_binding_completes_once_in_its_session_after_entra_issues_a_token_for_the_home_tenant()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        using var host = await StartAsync(fixture, teams);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var (appId, bot) = await TenantAppAsync(gateway, fixture, teams);
        var profile = await ProfileAsync(fixture, fixture.Tenant);

        var started = await gateway.InvokeAsync(new StartTeamsBindingRequest { AppId = appId, Settings = BindingSettings(profile), Forwarded = false }, Admin(fixture), Ct);
        var url = new Uri(started.Url);
        var query = HttpUtility.ParseQueryString(url.Query);
        Assert.Equal(($"/{Home}/v2.0/adminconsent", bot.AppId, "openid profile", started.PendingBindingId.ToString("D"),
                "https://tenant-a.corfedo.test/integrations/teams/consent/callback"),
            (url.AbsolutePath, query["client_id"], query["scope"], query["state"], query["redirect_uri"]));

        CompleteTeamsBindingRequest Complete(Guid tenant, bool consent = true) =>
            new() { PendingBindingId = started.PendingBindingId, AdminConsent = consent, Tenant = consent ? tenant : null };
        // Another session neither completes the binding nor uses it; a tenant app binds only its home tenant.
        Assert.Equal(TeamsBindingOutcome.OtherSession, (await gateway.InvokeAsync(Complete(Guid.Parse(Home)),
            Trusted(fixture.Authority with { ContinuityId = Guid.NewGuid() }), Ct)).Result.Outcome);
        var bound = (await gateway.InvokeAsync(Complete(Guid.Parse(Home)), Admin(fixture), Ct)).Result;
        Assert.Equal(TeamsBindingOutcome.Bound, bound.Outcome);
        Assert.Equal(TeamsBindingOutcome.Expired, (await gateway.InvokeAsync(Complete(Guid.Parse(Home)), Admin(fixture), Ct)).Result.Outcome);

        await using (var db = fixture.SystemDb())
        {
            var installation = await db.IntegrationInstallations.IgnoreQueryFilters().SingleAsync(Ct);
            Assert.Equal((bound.InstallationId, IntegrationProvider.Teams, appId, Home, "Contoso", "28:" + bot.AppId, IntegrationInstallationState.Active, profile),
                ((Guid?)installation.InstallationId, installation.Provider, installation.AppId, installation.ExternalWorkspaceId, installation.ExternalWorkspaceName,
                    installation.BotUserId, installation.State, installation.ProfileId));
            Assert.Equal((null, 0), (installation.CredentialSecretId, installation.Scopes.Length));
        }

        // A declined consent and consent from another tenant use the binding; nothing is added.
        var declined = await gateway.InvokeAsync(new StartTeamsBindingRequest { AppId = appId, Settings = BindingSettings(profile), Forwarded = false }, Admin(fixture), Ct);
        Assert.Equal(TeamsBindingOutcome.Declined, (await gateway.InvokeAsync(new CompleteTeamsBindingRequest
        {
            PendingBindingId = declined.PendingBindingId, AdminConsent = false, Error = "access_denied"
        }, Admin(fixture), Ct)).Result.Outcome);
        var foreign = await gateway.InvokeAsync(new StartTeamsBindingRequest { AppId = appId, Settings = BindingSettings(profile), Forwarded = false }, Admin(fixture), Ct);
        Assert.Equal(TeamsBindingOutcome.TenantMismatch, (await gateway.InvokeAsync(new CompleteTeamsBindingRequest
        {
            PendingBindingId = foreign.PendingBindingId, AdminConsent = true, Tenant = Guid.Parse(Customer)
        }, Admin(fixture), Ct)).Result.Outcome);
        Assert.Equal(TeamsBindingOutcome.Expired, (await gateway.InvokeAsync(new CompleteTeamsBindingRequest
        {
            PendingBindingId = foreign.PendingBindingId, AdminConsent = true, Tenant = Guid.Parse(Home)
        }, Admin(fixture), Ct)).Result.Outcome);
        await using (var db = fixture.SystemDb()) Assert.Equal(1, await db.IntegrationInstallations.IgnoreQueryFilters().CountAsync(Ct));
    }

    [Fact]
    public async Task A_deployment_app_binds_each_entra_tenant_once_it_has_consented_and_never_moves_one_to_another_workspace()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using (var setup = fixture.SystemDb())
        {
            (await setup.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.OtherTenant && x.ActorId == fixture.Actor, Ct)).Role =
                MembershipRole.Administrator;
            await setup.SaveChangesAsync(Ct);
        }
        await using var teams = await TeamsFake.StartAsync();
        var bot = teams.RegisterBot(Home);
        teams.AddSecret(bot, "configured");
        using var host = await DeploymentHostAsync(fixture, teams, bot);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var appId = TeamsDeploymentApp.IdOf(Guid.Parse(bot.AppId));
        var tenantB = Trusted(fixture.Authority with { TenantId = fixture.OtherTenant });
        Guid profileA = await ProfileAsync(fixture, fixture.Tenant), profileB = await ProfileAsync(fixture, fixture.OtherTenant);

        async Task<TeamsBindingResult> BindAsync(TrustedInvocation caller, Guid profile, string tenant)
        {
            var started = await gateway.InvokeAsync(new StartTeamsBindingRequest { AppId = appId, Settings = BindingSettings(profile), Forwarded = false }, caller, Ct);
            Assert.StartsWith(TeamsAddresses.EntraOrigin + "/organizations/v2.0/adminconsent?", started.Url);
            return (await gateway.InvokeAsync(new CompleteTeamsBindingRequest
            {
                PendingBindingId = started.PendingBindingId, AdminConsent = true, Tenant = Guid.Parse(tenant)
            }, caller, Ct)).Result;
        }

        // Entra issues no token for a tenant without the app's service principal: the consent is not found yet.
        var early = await BindAsync(Admin(fixture), profileA, Customer);
        Assert.Equal((TeamsBindingOutcome.ConsentNotFound, "AADSTS7000229"), (early.Outcome, early.EntraErrorCode));
        teams.GrantConsent(bot, Customer);
        teams.GrantConsent(bot, Other);
        Assert.Equal(TeamsBindingOutcome.Bound, (await BindAsync(Admin(fixture), profileA, Customer)).Outcome);
        Assert.Equal(TeamsBindingOutcome.Bound, (await BindAsync(tenantB, profileB, Other)).Outcome);
        Assert.Equal(TeamsBindingOutcome.TenantBoundToAnotherTenant, (await BindAsync(tenantB, profileB, Customer)).Outcome);
        // Binding an Entra tenant again keeps its installation.
        var again = await BindAsync(Admin(fixture), profileA, Customer);
        await using var db = fixture.SystemDb();
        var installations = await db.IntegrationInstallations.IgnoreQueryFilters().OrderBy(x => x.InstalledAt).ToListAsync(Ct);
        Assert.Equal([(fixture.Tenant, Customer), (fixture.OtherTenant, Other)], installations.Select(x => (x.TenantId, x.ExternalWorkspaceId)));
        Assert.Equal((TeamsBindingOutcome.Bound, installations[0].InstallationId), (again.Outcome, again.InstallationId));
    }

    [Fact]
    public async Task A_forwarded_binding_records_consent_without_a_session_and_binds_only_when_the_administrator_who_started_it_confirms()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        var bot = teams.RegisterBot(Home);
        teams.AddSecret(bot, "configured");
        using var host = await DeploymentHostAsync(fixture, teams, bot);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var appId = TeamsDeploymentApp.IdOf(Guid.Parse(bot.AppId));
        var profile = await ProfileAsync(fixture, fixture.Tenant);
        var hosting = host.Services.GetRequiredService<HostingOptions>();

        var started = await gateway.InvokeAsync(new StartTeamsBindingRequest { AppId = appId, Settings = BindingSettings(profile, "Customer"), Forwarded = true },
            Admin(fixture), Ct);
        var webhooks = hosting.FinderOrigin ?? hosting.PublicOrigin!;
        Assert.Equal(TeamsAddresses.ForwardedConsent(webhooks, started.PendingBindingId).AbsoluteUri, started.Url);
        var waiting = (await gateway.InvokeAsync(new ListTeamsBindingsRequest(), Admin(fixture), Ct)).Bindings.Single();
        Assert.Equal((TeamsBindingStatus.Waiting, "Customer", started.Url), (waiting.Status, waiting.TenantName, waiting.ConsentLink));
        // Nothing to confirm before consent; another administrator does not see the request.
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(new ConfirmTeamsBindingRequest { PendingBindingId = started.PendingBindingId }, Admin(fixture), Ct).AsTask())).Code);

        // The webhooks role leads the Microsoft administrator to admin consent and records the answer.
        var consentUrl = await ForwardAsync(fixture, hosting, started.PendingBindingId);
        var query = HttpUtility.ParseQueryString(new Uri(consentUrl!).Query);
        Assert.Equal((bot.AppId, started.PendingBindingId.ToString("D"), TeamsAddresses.ForwardedConsentCallback(webhooks).AbsoluteUri),
            (query["client_id"], query["state"], query["redirect_uri"]));
        teams.GrantConsent(bot, Customer);
        Assert.Equal(ForwardedConsentOutcome.Recorded, await RecordAsync(fixture, hosting, started.PendingBindingId, Customer));
        Assert.Equal(ForwardedConsentOutcome.Expired, await RecordAsync(fixture, hosting, started.PendingBindingId, Other));
        Assert.Null(await ForwardAsync(fixture, hosting, started.PendingBindingId));
        var granted = (await gateway.InvokeAsync(new GetTeamsBindingRequest { PendingBindingId = started.PendingBindingId }, Admin(fixture), Ct)).Binding;
        Assert.Equal((TeamsBindingStatus.Granted, (Guid?)Guid.Parse(Customer)), (granted.Status, granted.ConsentTenantId));
        await using (var db = fixture.SystemDb()) Assert.False(await db.IntegrationInstallations.IgnoreQueryFilters().AnyAsync(Ct));

        var confirmed = (await gateway.InvokeAsync(new ConfirmTeamsBindingRequest { PendingBindingId = started.PendingBindingId }, Admin(fixture), Ct)).Result;
        Assert.Equal(TeamsBindingOutcome.Bound, confirmed.Outcome);
        var view = (await gateway.InvokeAsync(new GetTeamsBindingRequest { PendingBindingId = started.PendingBindingId }, Admin(fixture), Ct)).Binding;
        Assert.Equal((TeamsBindingStatus.Confirmed, confirmed.InstallationId), (view.Status, view.InstallationId));
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(new ConfirmTeamsBindingRequest { PendingBindingId = started.PendingBindingId }, Admin(fixture), Ct).AsTask())).Code);
        Assert.Empty((await gateway.InvokeAsync(new ListTeamsBindingsRequest(), Admin(fixture), Ct)).Bindings);

        // A request that waits can be cancelled, one with consent rejected; a declined consent ends it. None binds.
        async Task<Guid> ForwardedAsync() =>
            (await gateway.InvokeAsync(new StartTeamsBindingRequest { AppId = appId, Settings = BindingSettings(profile, "Other"), Forwarded = true }, Admin(fixture), Ct))
            .PendingBindingId;
        var cancelled = await ForwardedAsync();
        Assert.Equal(TeamsBindingStatus.Cancelled, (await gateway.InvokeAsync(new EndTeamsBindingRequest
        {
            PendingBindingId = cancelled, Ending = TeamsBindingEnding.Cancelled
        }, Admin(fixture), Ct)).Binding.Status);
        Assert.Null(await ForwardAsync(fixture, hosting, cancelled));
        var rejected = await ForwardedAsync();
        Assert.Equal(ForwardedConsentOutcome.Recorded, await RecordAsync(fixture, hosting, rejected, Other));
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new EndTeamsBindingRequest
        {
            PendingBindingId = rejected, Ending = TeamsBindingEnding.Cancelled
        }, Admin(fixture), Ct).AsTask())).Code);
        Assert.Equal(TeamsBindingStatus.Rejected, (await gateway.InvokeAsync(new EndTeamsBindingRequest
        {
            PendingBindingId = rejected, Ending = TeamsBindingEnding.Rejected
        }, Admin(fixture), Ct)).Binding.Status);
        var declined = await ForwardedAsync();
        Assert.Equal(ForwardedConsentOutcome.Declined, await RecordAsync(fixture, hosting, declined, null));
        Assert.Equal(TeamsBindingStatus.Declined, (await gateway.InvokeAsync(new GetTeamsBindingRequest { PendingBindingId = declined }, Admin(fixture), Ct))
            .Binding.Status);
        await using (var db = fixture.SystemDb()) Assert.Equal(1, await db.IntegrationInstallations.IgnoreQueryFilters().CountAsync(Ct));
    }

    [Fact]
    public async Task A_binding_whose_lifetime_passed_binds_nothing_and_a_forwarded_one_takes_no_consent()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        using var host = await StartAsync(fixture, teams);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var (appId, _) = await TenantAppAsync(gateway, fixture, teams);
        var profile = await ProfileAsync(fixture, fixture.Tenant);
        var hosting = host.Services.GetRequiredService<HostingOptions>();
        var direct = await gateway.InvokeAsync(new StartTeamsBindingRequest { AppId = appId, Settings = BindingSettings(profile), Forwarded = false }, Admin(fixture), Ct);
        var forwarded = await gateway.InvokeAsync(new StartTeamsBindingRequest { AppId = appId, Settings = BindingSettings(profile, "Customer"), Forwarded = true },
            Admin(fixture), Ct);
        // Both lifetimes pass: 10 minutes for a direct binding, 7 days for a forwarded one.
        await using (var db = fixture.SystemDb())
            await db.IntegrationPendingInstalls.IgnoreQueryFilters().ExecuteUpdateAsync(x => x
                .SetProperty(p => p.CreatedAt, DateTimeOffset.UtcNow.AddDays(-8)).SetProperty(p => p.ExpiresAt, DateTimeOffset.UtcNow.AddSeconds(-1)), Ct);

        Assert.Equal(TeamsBindingOutcome.Expired, (await gateway.InvokeAsync(new CompleteTeamsBindingRequest
        {
            PendingBindingId = direct.PendingBindingId, AdminConsent = true, Tenant = Guid.Parse(Home)
        }, Admin(fixture), Ct)).Result.Outcome);
        Assert.Null(await ForwardAsync(fixture, hosting, forwarded.PendingBindingId));
        Assert.Equal(ForwardedConsentOutcome.Expired, await RecordAsync(fixture, hosting, forwarded.PendingBindingId, Home));
        Assert.Equal(TeamsBindingStatus.Expired, (await gateway.InvokeAsync(new GetTeamsBindingRequest { PendingBindingId = forwarded.PendingBindingId },
            Admin(fixture), Ct)).Binding.Status);
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(new ConfirmTeamsBindingRequest { PendingBindingId = forwarded.PendingBindingId }, Admin(fixture), Ct).AsTask())).Code);
        await using (var db = fixture.SystemDb()) Assert.False(await db.IntegrationInstallations.IgnoreQueryFilters().AnyAsync(Ct));
    }

    private static async Task<string?> ForwardAsync(IdentityFixture fixture, HostingOptions hosting, Guid pending)
    {
        await using var db = fixture.SystemDb();
        return await new TeamsForwardedConsentHandlers(db, hosting, TimeProvider.System).Handle(new ForwardTeamsConsentRequest { PendingBindingId = pending }, Ct);
    }

    private static async Task<ForwardedConsentOutcome> RecordAsync(IdentityFixture fixture, HostingOptions hosting, Guid pending, string? tenant)
    {
        await using var db = fixture.SystemDb();
        return await new TeamsForwardedConsentHandlers(db, hosting, TimeProvider.System).Handle(new RecordTeamsConsentRequest
        {
            PendingBindingId = pending, AdminConsent = tenant is not null, Tenant = tenant is null ? null : Guid.Parse(tenant)
        }, Ct);
    }

    private static async Task<IHost> DeploymentHostAsync(IdentityFixture fixture, TeamsFake teams, TeamsBot bot)
    {
        var host = await StartAsync(fixture, teams, directory =>
        {
            var secret = Path.Combine(directory, "teams.secret");
            File.WriteAllText(secret, "configured");
            return new()
            {
                ["Integrations:Teams:Apps:0:ApplicationId"] = bot.AppId, ["Integrations:Teams:Apps:0:TenantId"] = Home,
                ["Integrations:Teams:Apps:0:ClientSecretFile"] = secret
            };
        });
        var appId = TeamsDeploymentApp.IdOf(Guid.Parse(bot.AppId));
        await using var db = fixture.SystemDb();
        for (var deadline = DateTime.UtcNow.AddSeconds(10); !await db.IntegrationApps.IgnoreQueryFilters().AnyAsync(x => x.AppId == appId, Ct); await Task.Delay(50, Ct))
            Assert.True(DateTime.UtcNow < deadline, "The deployment app's row was not written.");
        return host;
    }
}
