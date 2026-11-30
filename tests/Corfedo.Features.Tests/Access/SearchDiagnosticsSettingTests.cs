using System.Text.Json;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Search.Diagnostics;
using Corfedo.Features.Settings;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Snapshots;
using Corfedo.Testing.Processes;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Features.Tests.Access;

[Trait("Category", "Integration")]
public sealed class SearchDiagnosticsSettingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(SearchDiagnosticsVisibility.None, false, false)]
    [InlineData(SearchDiagnosticsVisibility.Administrators, true, false)]
    [InlineData(SearchDiagnosticsVisibility.Everyone, true, true)]
    public void The_setting_and_the_permission_decide_who_receives_diagnostics(SearchDiagnosticsVisibility setting, bool administrator, bool member)
    {
        Assert.Equal(administrator, SearchDiagnosticsAccess.Allows(setting, TenantPermissions.ActiveAll));
        Assert.Equal(member, SearchDiagnosticsAccess.Allows(setting, TenantPermissions.SearchHistoryRead | TenantPermissions.SearchHistoryWrite));
    }

    // Administrators hold SearchDiagnosticsRead through every tenant permission; members see diagnostics only when the setting is Everyone.
    // The settings page reads the stored setting; search's cached TenantSettings follows each change through the change feed.
    [Fact]
    public async Task Tenant_access_reports_whether_each_member_may_request_diagnostics()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var member = fixture.Authority with { ActorId = fixture.OtherActor };
        var admin = await Invoke(host, new GetTenantAccessRequest(), fixture.Authority);
        Assert.Equal((true, TenantSearchDiagnostics.Administrators), (admin.SearchDiagnosticsAllowed, admin.SearchDiagnostics));
        Assert.NotEqual(TenantPermissions.None, admin.Access.Permissions & TenantPermissions.SearchDiagnosticsRead);
        var plain = await Invoke(host, new GetTenantAccessRequest(), member);
        Assert.Equal((false, (TenantSearchDiagnostics?)null), (plain.SearchDiagnosticsAllowed, plain.SearchDiagnostics));

        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await Invoke(host, new ChangeSearchDiagnosticsRequest { Setting = TenantSearchDiagnostics.Everyone }, member))).Code);
        var cached = host.Services.GetRequiredService<SnapshotStore<Guid, TenantSettings>>();
        Assert.Equal(SearchDiagnosticsVisibility.Administrators, (await cached.GetAsync(fixture.Tenant, Ct))!.SearchDiagnostics);
        await Invoke(host, new ChangeSearchDiagnosticsRequest { Setting = TenantSearchDiagnostics.Everyone }, fixture.Authority);
        Assert.True((await Invoke(host, new GetTenantAccessRequest(), member)).SearchDiagnosticsAllowed);
        await Eventual.UntilAsync(async () => (await cached.GetAsync(fixture.Tenant, Ct))!.SearchDiagnostics == SearchDiagnosticsVisibility.Everyone,
            "the cached tenant settings to follow the change");
        await Invoke(host, new ChangeSearchDiagnosticsRequest { Setting = TenantSearchDiagnostics.None }, fixture.Authority);
        Assert.False((await Invoke(host, new GetTenantAccessRequest(), fixture.Authority)).SearchDiagnosticsAllowed);
        await Eventual.UntilAsync(async () => (await cached.GetAsync(fixture.Tenant, Ct))!.SearchDiagnostics == SearchDiagnosticsVisibility.None,
            "the cached tenant settings to follow the change");

        await using var db = fixture.TenantDb();
        var stored = await db.TenantSettings.SingleAsync(Ct);
        Assert.Equal((SearchDiagnosticsVisibility.None, 2L), (stored.SearchDiagnostics, stored.Revision));
        Assert.Equal([new AuditChange<string> { From = "administrators", To = "everyone" }, new AuditChange<string> { From = "everyone", To = "none" }],
            (await db.AuditEvents.OrderBy(x => x.CreatedAt).Where(x => x.Action == AuditActions.SearchDiagnosticsChanged.Name).Select(x => x.Detail!)
                .ToArrayAsync(Ct)).Select(x => JsonSerializer.Deserialize<AuditChange<string>>(x, JsonSerializerOptions.Web)));
        // Each change announces its settings revision; tenant authorization does not reload for it.
        Assert.Equal(new long[] { 1, 2 }, await db.ChangeFeed.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess])
            .Where(x => x.Kind == Corfedo.Data.Entities.System.ChangeKind.TenantSettings && x.TenantId == fixture.Tenant).OrderBy(x => x.Id)
            .Select(x => x.Revision).ToArrayAsync(Ct));
        Assert.False(await db.ChangeFeed.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess])
            .AnyAsync(x => x.Kind == Corfedo.Data.Entities.System.ChangeKind.TenantAccess && x.TenantId == fixture.Tenant, Ct));
    }

    private static async Task<TResponse> Invoke<TResponse>(IHost host, IOperation<TResponse> request, InvocationAuthority authority) =>
        await host.Services.GetRequiredService<OperationInvoker>().InvokeAsync(request, new TrustedInvocation(AccessTransport.TestSender(), authority), Ct);

    private static async Task<IHost> StartAsync(IdentityFixture fixture)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway);
        await host.StartAsync(Ct);
        return host;
    }
}
