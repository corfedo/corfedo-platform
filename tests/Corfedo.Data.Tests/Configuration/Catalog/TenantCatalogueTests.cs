using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Data.Tests.Configuration.Catalog;

[Trait("Category", "Integration")]
public sealed class TenantCatalogueTests
{
    // Catalogue authority requires a real tenant and a positive revision even when application validation is bypassed.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Database_rejects_unknown_tenant_and_nonpositive_revision(bool missingTenant)
    {
        await using var f = await IdentityFixture.CreateAsync(); await using var db = f.SystemDb();
        var tenant = missingTenant ? Guid.NewGuid() : f.Tenant; var revision = missingTenant ? 1 : 0;
        var error = await Assert.ThrowsAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO catalog.tenant_catalogue ("TenantId", "Revision") VALUES ({tenant}, {revision})
            """, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(missingTenant ? PostgresErrorCodes.ForeignKeyViolation : PostgresErrorCodes.CheckViolation, error.SqlState);
    }
}
