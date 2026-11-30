using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Integrations;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Corfedo.Testing.Integrations;
using Corfedo.Testing.Teams;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Corfedo.Features.Tests.Integrations.Teams.TeamsTestHost;

namespace Corfedo.Features.Tests.Integrations.Teams;

/// <summary>The settings only a Teams installation has, read and changed through the Gateway.</summary>
[Trait("Category", "Integration")]
public sealed class TeamsInstallationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Personal_chat_threads_are_on_until_turned_off_and_each_change_advances_the_installation_and_is_audited()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        using var host = await StartAsync(fixture, teams);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var installation = await IntegrationTestData.TeamsInstallAsync(fixture);

        Assert.True((await gateway.InvokeAsync(new GetTeamsInstallationRequest { InstallationId = installation.InstallationId }, Admin(fixture), Ct))
            .Settings.PersonalChatThreads);
        var change = new ChangeTeamsInstallationRequest { InstallationId = installation.InstallationId, ExpectedRevision = 1, PersonalChatThreads = false };
        var changed = await gateway.InvokeAsync(change, Admin(fixture), Ct);
        Assert.Equal((2L, false), (changed.Installation.Summary.Revision, changed.Settings.PersonalChatThreads));
        Assert.False((await gateway.InvokeAsync(new GetTeamsInstallationRequest { InstallationId = installation.InstallationId }, Admin(fixture), Ct))
            .Settings.PersonalChatThreads);
        // The same value changes nothing; a revision the caller did not see is refused.
        Assert.Equal(2L, (await gateway.InvokeAsync(change with { ExpectedRevision = 2 }, Admin(fixture), Ct)).Installation.Summary.Revision);
        Assert.Equal(FailureCode.RevisionChanged, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(change with { PersonalChatThreads = true }, Admin(fixture), Ct).AsTask())).Code);
        Assert.True((await gateway.InvokeAsync(change with { ExpectedRevision = 2, PersonalChatThreads = true }, Admin(fixture), Ct)).Settings.PersonalChatThreads);

        await using var tenant = fixture.TenantDb();
        Assert.True((await tenant.TeamsInstallations.AsNoTracking().SingleAsync(Ct)).PersonalChatThreads);
        var audits = await tenant.AuditEvents.Where(x => x.Action == AuditActions.IntegrationChanged.Name).Select(x => x.Detail).ToListAsync(Ct);
        Assert.Equal(["{\"fields\": [\"personal_chat_threads\"]}", "{\"fields\": [\"personal_chat_threads\"]}"], audits);
        await using var db = fixture.SystemDb();
        var announced = await db.ChangeFeed.Where(x => x.Kind == ChangeKind.IntegrationInstallation && x.Key == installation.InstallationId.ToString("D"))
            .OrderBy(x => x.Id).Select(x => x.Revision).ToArrayAsync(Ct);
        Assert.Equal([2L, 3L], announced);
    }

    [Fact]
    public async Task Installations_of_other_providers_and_tenants_have_no_teams_settings_and_a_removed_one_cannot_change()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using var teams = await TeamsFake.StartAsync();
        using var host = await StartAsync(fixture, teams);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var slack = await IntegrationTestData.InstallAsync(fixture);
        var other = await IntegrationTestData.InstallAsync(fixture, tenant: fixture.OtherTenant);
        var removed = await IntegrationTestData.TeamsInstallAsync(fixture);
        await using (var db = fixture.TenantDb())
        {
            var row = await db.IntegrationInstallations.SingleAsync(x => x.InstallationId == removed.InstallationId, Ct);
            (row.State, row.UninstalledAt) = (Corfedo.Data.Entities.Integrations.IntegrationInstallationState.Uninstalled, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(Ct);
        }

        foreach (var id in new[] { slack.InstallationId, other.InstallationId })
        {
            Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() =>
                gateway.InvokeAsync(new GetTeamsInstallationRequest { InstallationId = id }, Admin(fixture), Ct).AsTask())).Code);
            Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new ChangeTeamsInstallationRequest
                { InstallationId = id, ExpectedRevision = 1, PersonalChatThreads = false }, Admin(fixture), Ct).AsTask())).Code);
        }
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new ChangeTeamsInstallationRequest
            { InstallationId = removed.InstallationId, ExpectedRevision = 1, PersonalChatThreads = false }, Admin(fixture), Ct).AsTask())).Code);
    }
}
