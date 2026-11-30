using Corfedo.Testing.Identity;
using Corfedo.Data.Entities.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Testing.Application.Access;

public static class AccessTestData
{
    public static async Task<IdentityFixture> AdministratorAsync()
    {
        var fixture = await IdentityFixture.CreateAsync();
        await using var db = fixture.TenantDb();
        (await db.Memberships.SingleAsync(x => x.ActorId == fixture.Actor)).Role = MembershipRole.Administrator;
        db.Memberships.Add(new() { TenantId = fixture.Tenant, ActorId = fixture.OtherActor });
        await db.SaveChangesAsync();
        return fixture;
    }

}
