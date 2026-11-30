using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.Tests.NetworkPolicies;

[Trait("Category", "Integration")]
public sealed class NetworkPolicyManagementTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Network_policy_changes_are_revision_checked_refuse_self_exclusion_and_are_audited_and_announced()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var member = ClientConnectionSeed.MemberAuthority(fixture);
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = transport.Local;
        var admin = fixture.Authority with { Provenance = fixture.Authority.Provenance with { NetworkAddress = "203.0.113.9" } };
        long Announcements() { using var db = fixture.SystemDb(); return db.ChangeFeed.LongCount(x => x.Kind == ChangeKind.TenantAccess && x.TenantId == fixture.Tenant); }
        var announced = Announcements();

        var initial = await gateway.InvokeAsync(new GetNetworkPolicyRequest(), admin, Ct);
        Assert.Null(initial.Policy.Networks); Assert.Equal((0L, "203.0.113.9"), (initial.Policy.Revision, initial.CurrentAddress));
        var refused = await Assert.ThrowsAsync<OperationFailure>(async () =>
            await gateway.InvokeAsync(new SetNetworkPolicyRequest { Networks = ["10.0.0.0/8"], ExpectedRevision = 0 }, admin, Ct));
        Assert.Equal(FailureCode.InvalidArgument, refused.Code);
        Assert.Contains("203.0.113.9", refused.Message);

        var created = (await gateway.InvokeAsync(new SetNetworkPolicyRequest { Networks = ["203.0.113.0/24", "2001:DB8::/32"], ExpectedRevision = 0 }, admin, Ct)).Policy;
        Assert.Equal(["203.0.113.0/24", "2001:db8::/32"], created.Networks); Assert.Equal(1L, created.Revision);
        Assert.Equal(FailureCode.RevisionChanged, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await gateway.InvokeAsync(new SetNetworkPolicyRequest { Networks = ["203.0.113.9"], ExpectedRevision = 0 }, admin, Ct))).Code);
        var narrowed = (await gateway.InvokeAsync(new SetNetworkPolicyRequest { Networks = ["203.0.113.9"], ExpectedRevision = 1 }, admin, Ct)).Policy;
        Assert.Equal(["203.0.113.9/32"], narrowed.Networks); Assert.Equal(2L, narrowed.Revision);
        // Without a request address (an internal caller) there is nothing to protect.
        var internalCaller = (await gateway.InvokeAsync(new SetNetworkPolicyRequest { Networks = ["10.0.0.0/8"], ExpectedRevision = 2 }, fixture.Authority, Ct)).Policy;
        Assert.Equal(3L, internalCaller.Revision);
        var off = (await gateway.InvokeAsync(new SetNetworkPolicyRequest { Networks = null, ExpectedRevision = 3 }, admin, Ct)).Policy;
        Assert.Null(off.Networks); Assert.Equal(0L, off.Revision);

        foreach (var call in new Func<Task>[]
        {
            async () => await gateway.InvokeAsync(new GetNetworkPolicyRequest(), member, Ct),
            async () => await gateway.InvokeAsync(new SetNetworkPolicyRequest { Networks = null, ExpectedRevision = 0 }, member, Ct)
        })
            Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(call)).Code);
        foreach (var invalid in new IReadOnlyList<string>[] { [], ["10.0.0.1/8"], ["0.0.0.0/0"], ["10.0.0.1", "10.0.0.1/32"] })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () =>
                await gateway.InvokeAsync(new SetNetworkPolicyRequest { Networks = invalid, ExpectedRevision = 0 }, admin, Ct))).Code);

        await using var tenant = fixture.TenantDb();
        Assert.Equal(4, await tenant.AuditEvents.CountAsync(x => x.Action == AuditActions.NetworkPolicyChanged.Name, Ct));
        Assert.Equal(announced + 4, Announcements());
        Assert.False(await tenant.NetworkPolicies.AnyAsync(Ct));
    }
}
