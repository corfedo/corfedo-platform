using Corfedo.Data.Entities.Identity;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Data.Tests.Context;

[Trait("Category", "Integration")]
public sealed class ServiceAccountWriteValidationTests
{
    [Fact]
    public async Task Tenant_can_insert_an_active_service_account_with_its_profile_and_membership_in_one_save()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var actor = Guid.NewGuid();
        await using (var db = fixture.TenantDb())
        {
            db.AddRange(new Actor { ActorId = actor, Kind = ActorKind.ServiceAccount },
                new TenantMembership { TenantId = fixture.Tenant, ActorId = actor },
                new ServiceAccount { ActorId = actor, TenantId = fixture.Tenant, Name = "Account", CreatedByActorId = fixture.Actor, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await using var observer = fixture.SystemDb();
        Assert.Equal(ActorKind.ServiceAccount, (await observer.Actors.SingleAsync(x => x.ActorId == actor, TestContext.Current.CancellationToken)).Kind);
        await using var tenant = fixture.TenantDb();
        Assert.Equal(actor, (await tenant.ServiceAccounts.SingleAsync(TestContext.Current.CancellationToken)).ActorId);
        Assert.Equal(MembershipState.Active, (await tenant.Memberships.SingleAsync(x => x.ActorId == actor, TestContext.Current.CancellationToken)).State);
    }

    [Theory]
    [InlineData(ActorKind.User, ActorState.Active, true, true, false)]
    [InlineData(ActorKind.System, ActorState.Active, true, true, false)]
    [InlineData(ActorKind.ServiceAccount, ActorState.Disabled, true, true, false)]
    [InlineData(ActorKind.ServiceAccount, ActorState.Active, false, true, false)]
    [InlineData(ActorKind.ServiceAccount, ActorState.Active, true, false, false)]
    [InlineData(ActorKind.ServiceAccount, ActorState.Active, false, false, false)]
    [InlineData(ActorKind.ServiceAccount, ActorState.Active, true, true, true)]
    public async Task Tenant_rejects_identity_insert_without_the_exact_active_service_account_binding(
        ActorKind kind, ActorState state, bool profile, bool membership, bool foreignTenant)
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        await using var db = fixture.TenantDb();
        var actor = Guid.NewGuid(); var tenant = foreignTenant ? fixture.OtherTenant : fixture.Tenant;
        db.Actors.Add(new() { ActorId = actor, Kind = kind, State = state });
        if (membership) db.Memberships.Add(new() { ActorId = actor, TenantId = tenant });
        if (profile) db.ServiceAccounts.Add(new() { ActorId = actor, TenantId = tenant, Name = "Account" });
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        await using var observer = fixture.SystemDb();
        Assert.False(await observer.Actors.AnyAsync(x => x.ActorId == actor, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(ActorKind.User, false)]
    [InlineData(ActorKind.ServiceAccount, false)]
    [InlineData(ActorKind.System, false)]
    [InlineData(ActorKind.User, true)]
    [InlineData(ActorKind.ServiceAccount, true)]
    [InlineData(ActorKind.System, true)]
    public async Task Tenant_cannot_modify_or_delete_any_existing_actor(ActorKind kind, bool delete)
    {
        await using var fixture = await IdentityFixture.CreateAsync(kind);
        await using var db = fixture.TenantDb();
        var actor = await db.Actors.IgnoreQueryFilters([Corfedo.Data.Context.CorfedoQueryFilters.IdentityAccess])
            .SingleAsync(x => x.ActorId == fixture.Actor, TestContext.Current.CancellationToken);
        if (delete) db.Remove(actor); else actor.State = ActorState.Disabled;
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
    }
}
