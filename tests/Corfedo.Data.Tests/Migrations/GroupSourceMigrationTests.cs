using Corfedo.Data.Entities.Identity;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Data.Tests.Migrations;

/// <summary>The constraints that keep a group's source, its connection and its claim values consistent.</summary>
[Trait("Category", "Integration")]
public sealed class GroupSourceMigrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Claim_values_exist_only_on_claims_groups()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        await using var db = fixture.SystemDb();
        db.GroupClaimValues.Add(new() { TenantId = fixture.Tenant, GroupId = fixture.Group, ClaimValue = "engineering" });
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation,
            Assert.IsType<PostgresException>((await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct))).InnerException).SqlState);
        db.ChangeTracker.Clear();
        await db.Groups.IgnoreQueryFilters().Where(x => x.GroupId == fixture.Group).ExecuteUpdateAsync(x => x
            .SetProperty(g => g.SourceKind, GroupSourceKind.SignInClaims).SetProperty(g => g.SourceConnectionId, fixture.Connection), Ct);
        db.GroupClaimValues.Add(new() { TenantId = fixture.Tenant, GroupId = fixture.Group, ClaimValue = "engineering" });
        await db.SaveChangesAsync(Ct);
        // A claims group with values cannot become manual until its values are deleted.
        var source = await Assert.ThrowsAsync<PostgresException>(() => db.Groups.IgnoreQueryFilters().Where(x => x.GroupId == fixture.Group).ExecuteUpdateAsync(x => x
            .SetProperty(g => g.SourceKind, GroupSourceKind.Manual).SetProperty(g => g.SourceConnectionId, (Guid?)null), Ct));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, source.SqlState);
        // The source and its connection go together.
        var unowned = await Assert.ThrowsAsync<PostgresException>(() => db.Groups.IgnoreQueryFilters().Where(x => x.GroupId == fixture.Group).ExecuteUpdateAsync(x => x
            .SetProperty(g => g.SourceConnectionId, (Guid?)null), Ct));
        Assert.Equal(PostgresErrorCodes.CheckViolation, unowned.SqlState);
    }
}
