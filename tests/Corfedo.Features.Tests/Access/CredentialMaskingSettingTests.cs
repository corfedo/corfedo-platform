using System.Text.Json;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Features.Repositories;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Features.Tests.Access;

[Trait("Category", "Integration")]
public sealed class CredentialMaskingSettingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The effective value is the stored choice unless the installation forces masking; the workspace hash changes exactly when it does.
    [Fact]
    public void The_ceiling_decides_the_effective_value_and_the_workspace_hash()
    {
        RepositoryOptions choice = new(), always = new() { CredentialMasking = CredentialMaskingCeiling.Always };
        Assert.False(BuildInputs.Workspace(false, choice).MaskCredentials); Assert.True(BuildInputs.Workspace(true, choice).MaskCredentials);
        Assert.True(BuildInputs.Workspace(false, always).MaskCredentials); Assert.True(BuildInputs.Workspace(true, always).MaskCredentials);
        Assert.NotEqual(BuildInputs.Workspace(false, choice).Hash, BuildInputs.Workspace(true, choice).Hash);
        Assert.Equal(BuildInputs.Workspace(true, choice).Hash, BuildInputs.Workspace(false, always).Hash);
    }

    // SettingsWrite holders read and change the setting; each change is audited and advances the settings revision, the same value writes
    // nothing.
    [Fact]
    public async Task Administrators_turn_masking_off_and_on()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var member = fixture.Authority with { ActorId = fixture.OtherActor };
        Assert.Equal(new TenantCredentialMasking { Enabled = true, Forced = false }, (await Invoke(host, new GetTenantAccessRequest(), fixture.Authority)).CredentialMasking);
        Assert.Null((await Invoke(host, new GetTenantAccessRequest(), member)).CredentialMasking);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await Invoke(host, new ChangeCredentialMaskingRequest { Enabled = false }, member))).Code);

        Assert.False((await Invoke(host, new ChangeCredentialMaskingRequest { Enabled = false }, fixture.Authority)).Enabled);
        Assert.False((await Invoke(host, new ChangeCredentialMaskingRequest { Enabled = false }, fixture.Authority)).Enabled);
        Assert.False((await Invoke(host, new GetTenantAccessRequest(), fixture.Authority)).CredentialMasking!.Enabled);
        Assert.True((await Invoke(host, new ChangeCredentialMaskingRequest { Enabled = true }, fixture.Authority)).Enabled);

        await using var db = fixture.TenantDb();
        var stored = await db.TenantSettings.SingleAsync(Ct);
        Assert.Equal((true, 2L), (stored.MaskCredentials, stored.Revision));
        Assert.Equal([new AuditChange<string> { From = "on", To = "off" }, new AuditChange<string> { From = "off", To = "on" }],
            (await db.AuditEvents.OrderBy(x => x.CreatedAt).Where(x => x.Action == AuditActions.CredentialMaskingChanged.Name).Select(x => x.Detail!)
                .ToArrayAsync(Ct)).Select(x => JsonSerializer.Deserialize<AuditChange<string>>(x, JsonSerializerOptions.Web)));
    }

    // While the installation forces masking, the read reports it on and forced, and turning it off is refused without a write; the stored
    // choice stays.
    [Fact]
    public async Task A_forced_installation_refuses_turning_masking_off()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using (var db = fixture.TenantDb())
        {
            db.TenantSettings.Add(new() { TenantId = fixture.Tenant, Revision = 1, MaskCredentials = false });
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture, new Dictionary<string, string?> { ["Repositories:CredentialMasking"] = "Always" });
        Assert.Equal(new TenantCredentialMasking { Enabled = true, Forced = true }, (await Invoke(host, new GetTenantAccessRequest(), fixture.Authority)).CredentialMasking);
        var refused = await Assert.ThrowsAsync<OperationFailure>(async () =>
            await Invoke(host, new ChangeCredentialMaskingRequest { Enabled = false }, fixture.Authority));
        Assert.Equal((FailureCode.FailedPrecondition, "Your installation requires credential masking."), (refused.Code, refused.Message));

        await using var check = fixture.TenantDb();
        var stored = await check.TenantSettings.SingleAsync(Ct);
        Assert.Equal((false, 1L), (stored.MaskCredentials, stored.Revision));
        Assert.False(await check.AuditEvents.AnyAsync(x => x.Action == AuditActions.CredentialMaskingChanged.Name, Ct));
    }

    private static async Task<TResponse> Invoke<TResponse>(IHost host, IOperation<TResponse> request, InvocationAuthority authority) =>
        await host.Services.GetRequiredService<OperationInvoker>().InvokeAsync(request, new TrustedInvocation(AccessTransport.TestSender(), authority), Ct);

    private static async Task<IHost> StartAsync(IdentityFixture fixture, IReadOnlyDictionary<string, string?>? configuration = null)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway, configuration: configuration);
        await host.StartAsync(Ct);
        return host;
    }
}
