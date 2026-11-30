using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Data.Tests.Configuration.Identity;

[Trait("Category", "Integration")]
public sealed class TenantSlugPersistenceTests
{
    [Theory]
    [InlineData("a")]
    [InlineData("Upper")]
    [InlineData("-leading")]
    [InlineData("trailing-")]
    [InlineData("double--hyphen")]
    [InlineData("under_score")]
    [InlineData("toolong-toolong-toolong-toolong-toolong-x")]
    public async Task The_slug_format_is_a_database_constraint(string slug)
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        await using var db = fixture.SystemDb();
        db.Tenants.Add(new() { TenantId = Guid.NewGuid(), Name = "Invalid", Slug = slug });
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        // The column length rejects an over-long slug before the format check runs.
        Assert.Contains(Assert.IsType<PostgresException>(failure.InnerException).SqlState,
            new[] { PostgresErrorCodes.CheckViolation, PostgresErrorCodes.StringDataRightTruncation });
    }

    [Fact]
    public async Task Aliases_are_append_only_and_tenant_isolated()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        await using (var db = fixture.TenantDb())
        {
            var alias = await db.TenantSlugs.SingleAsync(TestContext.Current.CancellationToken);
            Assert.Equal("tenant-a", alias.Slug);
            db.TenantSlugs.Remove(alias);
            Assert.Contains("Append-only", (await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken))).Message);
        }
        await using var other = fixture.TenantDb(fixture.OtherTenant);
        Assert.Equal(["tenant-b"], await other.TenantSlugs.Select(x => x.Slug).ToArrayAsync(TestContext.Current.CancellationToken));
    }
}
