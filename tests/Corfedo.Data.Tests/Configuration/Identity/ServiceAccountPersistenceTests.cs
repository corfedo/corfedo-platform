using Corfedo.Data.Entities.Identity;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Data.Tests.Configuration.Identity;

[Trait("Category", "Integration")]
public sealed class ServiceAccountPersistenceTests
{
    [Fact]
    public async Task Names_are_case_insensitive_and_unique_within_each_tenant()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        await Add(fixture, fixture.Tenant, "Indexer");
        await Add(fixture, fixture.OtherTenant, "INDEXER");
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() => Add(fixture, fixture.Tenant, "INDEXER"));
        Assert.Equal("IX_service_accounts_TenantId_Name", Assert.IsType<PostgresException>(failure.InnerException).ConstraintName);
        await using var db = fixture.TenantDb();
        Assert.Single(await db.ServiceAccounts.ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Profile_requires_a_membership_in_its_own_tenant()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        await using var db = fixture.SystemDb();
        db.ServiceAccounts.Add(new() { ActorId = fixture.OtherActor, TenantId = fixture.Tenant, Name = "Account", CreatedByActorId = fixture.Actor,
            CreatedAt = DateTimeOffset.UtcNow });
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(failure.InnerException).SqlState);
    }

    [Fact]
    public async Task Profiles_reject_foreign_tenant_writes_and_immutable_provenance_changes()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var account = await Add(fixture, fixture.Tenant, "Account");
        await using (var db = fixture.TenantDb(fixture.OtherTenant))
        {
            Assert.Empty(await db.ServiceAccounts.ToListAsync(TestContext.Current.CancellationToken));
            db.ServiceAccounts.Add(new() { ActorId = Guid.NewGuid(), TenantId = fixture.Tenant, Name = "Foreign" });
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        }
        await using (var db = fixture.TenantDb())
        {
            (await db.ServiceAccounts.SingleAsync(TestContext.Current.CancellationToken)).CreatedByActorId = fixture.OtherActor;
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        }
        await using (var db = fixture.TenantDb())
        {
            db.Update(new ServiceAccount { ActorId = account, TenantId = fixture.Tenant, Name = "Detached" });
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        }
    }

    private static async Task<Guid> Add(IdentityFixture fixture, Guid tenant, string name)
    {
        await using var db = fixture.SystemDb();
        var actor = Guid.NewGuid();
        db.AddRange(new Actor { ActorId = actor, Kind = ActorKind.ServiceAccount }, new TenantMembership { TenantId = tenant, ActorId = actor },
            new ServiceAccount { TenantId = tenant, ActorId = actor, Name = name, CreatedByActorId = fixture.Actor, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return actor;
    }
}
