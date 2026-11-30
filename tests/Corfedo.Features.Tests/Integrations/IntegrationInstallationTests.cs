using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.System;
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
using SlackWebApiComponent = Corfedo.Features.Integrations.Slack.Composition.SlackWebApi;

namespace Corfedo.Features.Tests.Integrations;

[Trait("Category", "Integration")]
public sealed class IntegrationInstallationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Integration_administrators_read_and_change_installations_and_each_change_is_announced()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var installation = await IntegrationTestData.InstallAsync(fixture);
        var other = await IntegrationTestData.InstallAsync(fixture, tenant: fixture.OtherTenant);
        var first = await CatalogTestData.AddRepositoryAsync(fixture, external: "1");
        var second = await CatalogTestData.AddRepositoryAsync(fixture, external: "2");

        // A member needs the Integration administrator role; selecting repositories also needs to see them.
        var get = new GetIntegrationInstallationRequest { InstallationId = installation.InstallationId };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(get, Other(fixture), Ct).AsTask())).Code);
        var group = await gateway.InvokeAsync(new CreateGroupRequest { Name = "Integrations" }, Trusted(fixture.Authority), Ct);
        var joined = await gateway.InvokeAsync(new ChangeGroupMembersRequest { GroupId = group.GroupId, Add = [fixture.OtherActor], ExpectedRevision = group.Revision },
            Trusted(fixture.Authority), Ct);
        await gateway.InvokeAsync(new SetGroupRolesRequest { GroupId = group.GroupId, Roles = [AccessTenantRole.IntegrationAdministrator, AccessTenantRole.RepositoryReader],
            ExpectedRevision = joined.Revision }, Trusted(fixture.Authority), Ct);
        var listed = await gateway.InvokeAsync(new ListIntegrationInstallationsRequest(), Other(fixture), Ct);
        var summary = Assert.Single(listed.Installations);
        Assert.Equal(installation.InstallationId, summary.InstallationId);
        // The summary names its app, so the lists show an integration whose app is disabled.
        Assert.Equal((installation.AppId, true, false), (summary.App.AppId, summary.App.Own, summary.App.Disabled));
        await using (var system = fixture.SystemDb())
            await IntegrationTestData.SetAppStateAsync(system, installation.AppId, Corfedo.Data.Entities.Integrations.IntegrationAppState.Disabled);
        Assert.True(Assert.Single((await gateway.InvokeAsync(new ListIntegrationInstallationsRequest(), Other(fixture), Ct)).Installations).App.Disabled);
        Assert.True((await gateway.InvokeAsync(get, Other(fixture), Ct)).Installation.Summary.App.Disabled);
        await using (var system = fixture.SystemDb())
            await IntegrationTestData.SetAppStateAsync(system, installation.AppId, Corfedo.Data.Entities.Integrations.IntegrationAppState.Ready);
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(new GetIntegrationInstallationRequest { InstallationId = other.InstallationId }, Other(fixture), Ct).AsTask())).Code);

        var change = new ChangeIntegrationInstallationRequest
        {
            InstallationId = installation.InstallationId, ExpectedRevision = 1, Channels = [new() { Id = "C0ENG", Name = "engineering" }],
            ChannelMode = IntegrationChannelMode.Selected,
            Selection = new() { Mode = IntegrationSelectionMode.Only, RepositoryIds = [first, second] }
        };
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(change with { ProfileId = Guid.NewGuid() }, Other(fixture), Ct).AsTask())).Code);
        var changed = (await gateway.InvokeAsync(change, Other(fixture), Ct)).Installation;
        Assert.Equal((2L, IntegrationSelectionMode.Only, IntegrationChannelMode.Selected), (changed.Summary.Revision, changed.Selection.Mode, changed.ChannelMode));
        Assert.Equal(("C0ENG", "engineering"), (Assert.Single(changed.Channels).Id, changed.Channels[0].Name));
        // The installation was granted only some of the scopes the app needs; installing again grants the rest.
        Assert.Equal(["assistant:write", "app_mentions:read", "files:write", "users:read", "channels:read", "groups:read"], changed.Summary.MissingScopes);
        // A channel is a Slack or Teams channel ID with a name.
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(change with { Channels = [new() { Id = "C0ENG", Name = " " }] }, Other(fixture), Ct).AsTask())).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(change with { Channels = [new() { Id = "C0 ENG", Name = "engineering" }] }, Other(fixture), Ct).AsTask())).Code);
        new ChangeIntegrationInstallationRequest
        {
            InstallationId = installation.InstallationId, ExpectedRevision = 1, ChannelMode = IntegrationChannelMode.Selected, Selection = change.Selection,
            Channels = [new() { Id = "19:a1b2c3d4e5f6a7b8c9d0e1f2a3b4c5d6@thread.tacv2", Name = new string('t', 256) + " / " + new string('c', 50) }]
        }.Validate();
        Assert.Equal(FailureCode.RevisionChanged, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(change, Other(fixture), Ct).AsTask())).Code);
        // Widening keeps the access revision; removing a repository narrows the selection and advances it.
        var narrowed = (await gateway.InvokeAsync(change with { ExpectedRevision = 2, Selection = new() { Mode = IntegrationSelectionMode.Only, RepositoryIds = [first] } },
            Other(fixture), Ct)).Installation;
        Assert.Equal(3L, narrowed.Summary.Revision);

        await using var tenant = fixture.TenantDb();
        var stored = await tenant.IntegrationInstallations.AsNoTracking().SingleAsync(x => x.InstallationId == installation.InstallationId, Ct);
        Assert.Equal((3L, 3L), (stored.Revision, stored.AccessRevision));
        Assert.Equal([first], stored.Selection.RepositoryIds);
        Assert.Equal(("C0ENG", "engineering", Corfedo.Data.Entities.Integrations.IntegrationChannelMode.Selected),
            (Assert.Single(stored.Channels).Id, stored.Channels[0].Name, stored.ChannelMode));
        await using var db = fixture.SystemDb();
        var announced = await db.ChangeFeed.Where(x => x.Kind == ChangeKind.IntegrationInstallation && x.Key == installation.InstallationId.ToString("D"))
            .OrderBy(x => x.Id).Select(x => x.Revision).ToArrayAsync(Ct);
        Assert.Equal([2L, 3L], announced);
        var audits = await tenant.AuditEvents.Where(x => x.Action == AuditActions.IntegrationChanged.Name).OrderBy(x => x.CreatedAt).ToListAsync(Ct);
        Assert.Equal(2, audits.Count);
        Assert.Equal((AuditObjectKind.IntegrationInstallation, fixture.OtherActor, "{\"fields\": [\"selection\", \"channels\", \"channel_mode\"]}"),
            (audits[0].SubjectKind, audits[0].ActorId, audits[0].Detail));
    }

    [Fact]
    public async Task Suspension_and_uninstall_stop_the_installation_and_request_cancellation_of_its_runs()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var installation = await IntegrationTestData.InstallAsync(fixture);
        // The bot token is held in a tenant secret envelope until uninstall.
        await using (var db = fixture.TenantDb())
        {
            var tracked = await db.IntegrationInstallations.SingleAsync(Ct);
            tracked.CredentialSecretId = new SecretStorage(db, host.Services.GetRequiredService<SecretEncryption>()).AddTenant(fixture.Tenant, "slack-bot-token", "xoxb"u8);
            await db.SaveChangesAsync(Ct);
        }
        var id = installation.InstallationId;

        var suspended = (await gateway.InvokeAsync(new SuspendIntegrationInstallationRequest { InstallationId = id, ExpectedRevision = 1 }, Trusted(fixture.Authority), Ct))
            .Installation;
        Assert.Equal(IntegrationInstallationStatus.Suspended, suspended.Summary.Status);
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(
            new SuspendIntegrationInstallationRequest { InstallationId = id, ExpectedRevision = 2 }, Trusted(fixture.Authority), Ct).AsTask())).Code);
        var resumed = (await gateway.InvokeAsync(new ResumeIntegrationInstallationRequest { InstallationId = id, ExpectedRevision = 2 }, Trusted(fixture.Authority), Ct))
            .Installation;
        Assert.Equal(IntegrationInstallationStatus.Active, resumed.Summary.Status);
        var uninstalled = (await gateway.InvokeAsync(new UninstallIntegrationInstallationRequest { InstallationId = id, ExpectedRevision = 3 },
            Trusted(fixture.Authority), Ct)).Installation;
        Assert.Equal(IntegrationInstallationStatus.Uninstalled, uninstalled.Summary.Status);
        // The list holds installed integrations; uninstalled ones are listed apart, with when they were uninstalled.
        Assert.DoesNotContain((await gateway.InvokeAsync(new ListIntegrationInstallationsRequest(), Trusted(fixture.Authority), Ct)).Installations,
            x => x.InstallationId == id);
        var removed = Assert.Single((await gateway.InvokeAsync(new ListIntegrationInstallationsRequest { Uninstalled = true }, Trusted(fixture.Authority), Ct))
            .Installations);
        Assert.Equal(id, removed.InstallationId);
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new ChangeIntegrationInstallationRequest
            { InstallationId = id, ExpectedRevision = 4, Selection = new() }, Trusted(fixture.Authority), Ct).AsTask())).Code);

        await using var system = fixture.TenantDb();
        var stored = await system.IntegrationInstallations.SingleAsync(x => x.InstallationId == id, Ct);
        Assert.Equal((Corfedo.Data.Entities.Integrations.IntegrationInstallationState.Uninstalled, (Guid?)null), (stored.State, stored.CredentialSecretId));
        Assert.NotNull(stored.UninstalledAt);
        Assert.Equal(stored.UninstalledAt, removed.UninstalledAt);
        Assert.False(await system.SecretEnvelopes.AnyAsync(x => x.Purpose == "slack-bot-token", Ct));
        var actions = await system.AuditEvents.Where(x => x.SubjectKey == id.ToString("D")).OrderBy(x => x.CreatedAt).Select(x => x.Action).ToArrayAsync(Ct);
        Assert.Equal(["integration.suspended", "integration.resumed", "integration.uninstalled"], actions);
        // Suspension and uninstall each publish one revocation to the AI area's subscription.
        Assert.Equal(2, await RevocationsAsync(fixture));
    }

    // The settings page warns from this summary: a profile restricted to groups answers only their members, a deleted one nobody.
    [Fact]
    public async Task The_detail_names_its_profile_with_its_groups_or_deletion_its_installer_and_the_selected_repositories_the_caller_sees()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var support = await gateway.InvokeAsync(new CreateGroupRequest { Name = "Support" }, Trusted(fixture.Authority), Ct);
        var integrations = await gateway.InvokeAsync(new CreateGroupRequest { Name = "Integrations" }, Trusted(fixture.Authority), Ct);
        var joined = await gateway.InvokeAsync(new ChangeGroupMembersRequest { GroupId = integrations.GroupId, Add = [fixture.OtherActor],
            ExpectedRevision = integrations.Revision }, Trusted(fixture.Authority), Ct);
        await gateway.InvokeAsync(new SetGroupRolesRequest { GroupId = integrations.GroupId, Roles = [AccessTenantRole.IntegrationAdministrator],
            ExpectedRevision = joined.Revision }, Trusted(fixture.Authority), Ct);
        var profile = Guid.NewGuid();
        await using (var db = fixture.TenantDb())
        {
            db.AgentProfiles.Add(new() { ProfileId = profile, TenantId = fixture.Tenant, Name = "Support answers", Availability = AgentProfileAvailability.Groups,
                CreatedAt = DateTimeOffset.UtcNow });
            db.AgentProfileGroups.AddRange(new AgentProfileGroup { TenantId = fixture.Tenant, ProfileId = profile, GroupId = support.GroupId },
                new AgentProfileGroup { TenantId = fixture.Tenant, ProfileId = profile, GroupId = integrations.GroupId });
            await db.SaveChangesAsync(Ct);
        }
        var installation = await IntegrationTestData.InstallAsync(fixture, profile);
        var first = await CatalogTestData.AddRepositoryAsync(fixture, external: "1");
        var changed = (await gateway.InvokeAsync(new ChangeIntegrationInstallationRequest
        {
            InstallationId = installation.InstallationId, ExpectedRevision = 1, ProfileId = profile,
            Selection = new() { Mode = IntegrationSelectionMode.Only, RepositoryIds = [first] }
        }, Trusted(fixture.Authority), Ct)).Installation;

        Assert.Equal((profile, "Support answers", false, true), (changed.Profile!.ProfileId, changed.Profile.Name, changed.Profile.Deleted, changed.Profile.RestrictedToGroups));
        Assert.Equal(["Integrations", "Support"], changed.Profile.Groups);
        var repository = Assert.Single(changed.SelectedRepositories);
        Assert.Equal(first, repository.RepositoryId);
        await using (var db = fixture.TenantDb())
            Assert.Equal(await db.Memberships.Where(x => x.ActorId == fixture.Actor).Select(x => x.DisplayName).SingleAsync(Ct), changed.InstalledByName);
        // A member who cannot see the repository reads the selection without its name.
        var other = (await gateway.InvokeAsync(new GetIntegrationInstallationRequest { InstallationId = installation.InstallationId }, Other(fixture), Ct)).Installation;
        Assert.Equal([first], other.Selection.RepositoryIds);
        Assert.Empty(other.SelectedRepositories);

        // A deleted profile stays named, marked deleted, until another is chosen; none chosen has no profile.
        await using (var db = fixture.TenantDb())
        {
            (await db.AgentProfiles.SingleAsync(x => x.ProfileId == profile, Ct)).IsDeleted = true;
            await db.SaveChangesAsync(Ct);
        }
        var deleted = (await gateway.InvokeAsync(new GetIntegrationInstallationRequest { InstallationId = installation.InstallationId }, Trusted(fixture.Authority), Ct))
            .Installation.Profile;
        Assert.Equal(("Support answers", true), (deleted!.Name, deleted.Deleted));
        var cleared = (await gateway.InvokeAsync(new ChangeIntegrationInstallationRequest
        {
            InstallationId = installation.InstallationId, ExpectedRevision = 2, Selection = new() { Mode = IntegrationSelectionMode.Only, RepositoryIds = [first] }
        }, Trusted(fixture.Authority), Ct)).Installation;
        Assert.Null(cleared.Profile);
    }

    // Channels are chosen by name from what the installation's bot can see; the selection stores their IDs.
    [Fact]
    public async Task Channels_are_listed_through_the_installations_token_while_it_is_eligible()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var slack = await SlackFake.StartAsync();
        using var host = await StartAsync(fixture, slack);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var installation = await IntegrationTestData.InstallAsync(fixture);
        await using (var db = fixture.TenantDb())
        {
            var tracked = await db.IntegrationInstallations.SingleAsync(Ct);
            tracked.CredentialSecretId = new SecretStorage(db, host.Services.GetRequiredService<SecretEncryption>()).AddTenant(fixture.Tenant, "slack-bot-token", "xoxb-acme"u8);
            await db.SaveChangesAsync(Ct);
        }
        slack.AddBotToken(new("xoxb-acme", "A0ACME", installation.ExternalWorkspaceId, installation.BotUserId, "B0ACME"));
        slack.AddChannel(new("C0RAND", "random", Member: false));
        slack.AddChannel(new("C0ENG", "engineering"));
        slack.AddChannel(new("G0SEC", "security", Private: true));
        slack.AddChannel(new("G0HR", "hr", Private: true, Member: false));
        slack.AddChannel(new("C0OLD", "old", Archived: true));
        slack.AddChannel(new("C0EXT", "partners", ExternallyShared: true));
        var list = new ListIntegrationChannelsRequest { InstallationId = installation.InstallationId };

        // Channels shared with other organizations are listed; archived channels and private channels the app is not in are not.
        var listed = await gateway.InvokeAsync(list, Trusted(fixture.Authority), Ct);
        Assert.Equal([("C0ENG", "engineering", false, true), ("C0EXT", "partners", false, true), ("C0RAND", "random", false, false), ("G0SEC", "security", true, true)],
            listed.Channels.Select(x => (x.Id, x.Name, x.Private, x.Member)));
        Assert.False(listed.Truncated);

        // Without the scope, installing again is the way out; a suspended installation lists nothing.
        slack.WithholdScope("xoxb-acme", "channels:read");
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(list, Trusted(fixture.Authority), Ct).AsTask())).Code);
        await gateway.InvokeAsync(new SuspendIntegrationInstallationRequest { InstallationId = installation.InstallationId, ExpectedRevision = 1 }, Trusted(fixture.Authority), Ct);
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(list, Trusted(fixture.Authority), Ct).AsTask())).Code);
    }

    private static async Task<int> RevocationsAsync(IdentityFixture fixture)
    {
        await using var db = fixture.SystemDb();
        return await Corfedo.Testing.Hosting.Events.EventJobs.PublishedAsync(db, Corfedo.Ai.Runs.AiSubscriptions.InstallationRevoked, Ct);
    }

    private static TrustedInvocation Other(IdentityFixture fixture) =>
        Trusted(fixture.Authority with { ActorId = fixture.OtherActor, ContinuityId = Guid.NewGuid() });

    private static TrustedInvocation Trusted(InvocationAuthority caller) => new(AccessTransport.TestSender(), caller);

    private static async Task<IHost> StartAsync(IdentityFixture fixture, SlackFake? slack = null)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway, overrides: builder =>
        {
            if (slack is not null) builder.RouteHttpClient<SlackWebApiComponent, SlackWebApi>(slack.CreateHttpHandler);
        });
        await host.StartAsync(Ct);
        return host;
    }
}
