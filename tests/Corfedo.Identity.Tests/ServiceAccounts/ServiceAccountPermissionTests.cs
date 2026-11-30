using Corfedo.Contracts.Authorization;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Authorization;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.Tests.ServiceAccounts;

[Trait("Category", "Integration")]
public sealed class ServiceAccountPermissionTests
{
    [Theory]
    [InlineData(MembershipRole.Administrator, false, true)]
    [InlineData(MembershipRole.Member, true, true)]
    [InlineData(MembershipRole.Member, false, false)]
    public async Task Current_product_access_confers_service_account_permissions_only_to_administrators_and_access_managers(
        MembershipRole role, bool accessManager, bool expected)
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        await using var db = fixture.TenantDb();
        (await db.Memberships.SingleAsync(TestContext.Current.CancellationToken)).Role = role;
        if (accessManager) db.ActorGrants.Add(new() { TenantId = fixture.Tenant, ActorId = fixture.Actor, Role = TenantRole.AccessManager });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var access = await ProductAccessQueries.Members(db, fixture.Tenant, fixture.Actor).SingleAsync(TestContext.Current.CancellationToken);
        var required = TenantPermissions.ServiceAccountsRead | TenantPermissions.ServiceAccountsWrite;
        Assert.Equal(expected ? required : TenantPermissions.None, access.TenantPermissions & required);
    }
}
