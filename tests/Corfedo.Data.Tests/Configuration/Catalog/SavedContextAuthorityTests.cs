using Corfedo.Data.Entities.Catalog;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Data.Tests.Configuration.Catalog;

[Trait("Category", "Integration")]
public sealed class SavedContextAuthorityTests
{
    // Names are unique per owner after lower-casing; a member's personal context and a workspace context may share a name, and a workspace
    // context references no membership.
    [Fact]
    public async Task Names_are_unique_per_owner_case_insensitively()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await IdentityFixture.CreateAsync();
        await using (var db = f.SystemDb())
        {
            db.Memberships.Add(new() { TenantId = f.Tenant, ActorId = f.OtherActor });
            await db.SaveChangesAsync(ct);
        }
        SavedRepositoryContext Context(Guid? actor, string name) => new() { TenantId = f.Tenant, ActorId = actor, ContextId = Guid.NewGuid(), Name = name };
        async Task<string?> AddAsync(SavedRepositoryContext context)
        {
            await using var db = f.TenantDb(); db.SavedRepositoryContexts.Add(context);
            try { await db.SaveChangesAsync(ct); return null; }
            catch (DbUpdateException error) { return Assert.IsType<PostgresException>(error.InnerException).SqlState; }
        }
        Assert.Null(await AddAsync(Context(f.Actor, "Backend")));
        Assert.Null(await AddAsync(Context(f.OtherActor, "BACKEND")));
        Assert.Null(await AddAsync(Context(null, "backend")));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, await AddAsync(Context(f.Actor, "BackEnd")));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, await AddAsync(Context(null, "BACKEND")));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, await AddAsync(Context(Guid.NewGuid(), "Backend")));
        Assert.Equal(PostgresErrorCodes.CheckViolation, await AddAsync(Context(null, "")));
        var described = Context(null, "Described"); described.Description = "";
        Assert.Equal(PostgresErrorCodes.CheckViolation, await AddAsync(described));
    }

}
