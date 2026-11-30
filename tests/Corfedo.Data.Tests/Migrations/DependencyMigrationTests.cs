using System.Collections;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Data.Execution;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Data.Tests.Migrations;

[Trait("Category", "Integration")]
public sealed class DependencyMigrationTests
{
    [Fact]
    public async Task Ecosystem_constraints_of_the_migrated_schema_match_the_model()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await PostgresDatabase.CreateEmptyAsync();
        await using var db = Context(database);
        await db.Database.MigrateAsync(ct);
        var after = await ConstraintsAsync(db, ct);
        Assert.NotEmpty(after);
        Assert.All(after, x => Assert.Contains("\"Ecosystem\" <= 18", x));

        await db.Database.MigrateAsync(ct);
        await using var fresh = await PostgresDatabase.CreateEmptyAsync();
        await using var model = Context(fresh);
        await model.Database.EnsureCreatedAsync(ct);
        Assert.Equal(await ConstraintsAsync(model, ct), await ConstraintsAsync(db, ct));
        Assert.False(db.Database.HasPendingModelChanges());
    }

    // Names and texts of the directory tables order ordinally, and the indexes serve the directory's order, its name filter and
    // a page's hydration by package.
    [Fact]
    public async Task Directory_tables_use_ordinal_collation_and_the_directory_indexes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await PostgresDatabase.CreateEmptyAsync();
        await using var db = Context(database);
        await db.Database.MigrateAsync(ct);
        var collated = await db.Database.SqlQuery<string>($"""
            SELECT table_name || '.' || column_name AS "Value" FROM information_schema.columns
            WHERE table_schema = 'intelligence' AND collation_name = 'C' AND (table_name LIKE 'dependency_directory%'
                OR table_name LIKE 'dependency_workspace%')
            ORDER BY 1
            """).ToArrayAsync(ct);
        Assert.Equal([
            "dependency_directory_findings.CanonicalName", "dependency_directory_uses.CanonicalName", "dependency_directory_uses.Name",
            "dependency_directory_uses.Text", "dependency_workspace_packages.CanonicalName", "dependency_workspace_packages.Name",
            "dependency_workspace_versions.CanonicalName", "dependency_workspace_versions.Name", "dependency_workspace_versions.Text"], collated);
        var indexes = await db.Database.SqlQuery<string>($"""
            SELECT indexname || ':' || substring(indexdef FROM ' USING .*') AS "Value" FROM pg_indexes
            WHERE schemaname = 'intelligence' AND indexname IN ('IX_dependency_workspace_packages_ranking', 'IX_dependency_workspace_packages_name_search',
                'IX_dependency_directory_uses_by_package', 'IX_dependency_directory_repositories_TenantId_Ordinal')
            ORDER BY 1
            """).ToArrayAsync(ct);
        Assert.Equal([
            "IX_dependency_directory_repositories_TenantId_Ordinal: USING btree (\"TenantId\", \"Ordinal\")",
            "IX_dependency_directory_uses_by_package: USING btree (\"TenantId\", \"Ecosystem\", \"CanonicalName\", \"RepositoryId\") INCLUDE (\"Name\")",
            "IX_dependency_workspace_packages_name_search: USING btree (\"TenantId\", lower((\"CanonicalName\")::text))",
            "IX_dependency_workspace_packages_ranking: USING btree (\"TenantId\", \"MaxRank\" DESC, \"Repositories\" DESC, \"CanonicalName\", \"Ecosystem\")"],
            indexes);
        Assert.True(await db.Database.SqlQuery<bool>($"""
            SELECT indisunique AS "Value" FROM pg_index WHERE indexrelid = 'intelligence."IX_dependency_directory_repositories_TenantId_Ordinal"'::regclass
            """).SingleAsync(ct));
    }

    // A repository's uses belong to its directory row and go with it.
    [Fact]
    public async Task Uses_are_deleted_with_their_directory_repository()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await IdentityFixture.CreateAsync();
        await using var db = fixture.SystemDb();
        var repository = await CatalogTestData.AddRepositoryAsync(fixture);
        db.DependencyDirectories.Add(new() { TenantId = fixture.Tenant, NextOrdinal = 1, SetLength = 1024 });
        db.DependencyDirectoryRepositories.Add(new() { TenantId = fixture.Tenant, RepositoryId = repository, Ordinal = 0 });
        db.DependencyDirectoryUses.Add(new()
        {
            TenantId = fixture.Tenant, RepositoryId = repository, Ecosystem = DependencyEcosystem.Npm, CanonicalName = "left-pad",
            Origin = PackageOrigin.Installed, Text = "1.3.0", Name = "left-pad", Directness = DependencyDirectness.Direct, Instances = 2
        });
        await db.SaveChangesAsync(ct);

        await db.DependencyDirectoryRepositories.Where(x => x.RepositoryId == repository).ExecuteDeleteAsync(ct);
        Assert.False(await db.DependencyDirectoryUses.AnyAsync(x => x.RepositoryId == repository, ct));
    }

    // While repositories use a package its set is either sparse or dense and holds exactly that many repositories; a row with
    // findings only has no set.
    [Theory]
    [InlineData("sparse", true)] [InlineData("dense", true)] [InlineData("findings-only", true)]
    [InlineData("neither", false)] [InlineData("both", false)] [InlineData("sparse-count", false)] [InlineData("dense-count", false)]
    [InlineData("unused-with-set", false)]
    public async Task Package_set_is_sparse_or_dense_while_used(string shape, bool accepted)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await IdentityFixture.CreateAsync();
        await using var db = fixture.SystemDb();
        db.DependencyDirectories.Add(new() { TenantId = fixture.Tenant, NextOrdinal = 3, SetLength = 1024 });
        await db.SaveChangesAsync(ct);
        var bits = new BitArray(1024); bits[0] = true; bits[2] = true;
        var (repositories, members, memberBits) = shape switch
        {
            "sparse" => (2, new[] { 0, 2 }, null),
            "dense" => (2, null, bits),
            "findings-only" => (0, null, null),
            "neither" => (2, null, null),
            "both" => (2, new[] { 0, 2 }, bits),
            "sparse-count" => (3, new[] { 0, 2 }, null),
            "dense-count" => (1, null, bits),
            _ => (0, new[] { 0 }, (BitArray?)null)
        };
        db.DependencyWorkspacePackages.Add(new()
        {
            TenantId = fixture.Tenant, Ecosystem = DependencyEcosystem.Npm, CanonicalName = "left-pad", Name = "left-pad",
            Repositories = repositories, Members = members, MemberBits = memberBits
        });
        if (accepted) await db.SaveChangesAsync(ct);
        else Assert.Equal(PostgresErrorCodes.CheckViolation, Assert.IsType<PostgresException>((await Assert.ThrowsAsync<DbUpdateException>(
            () => db.SaveChangesAsync(ct))).InnerException).SqlState);
    }

    private static CorfedoDbContext Context(PostgresDatabase database) =>
        new(ProductDatabaseOptions.Create(database.ConnectionString), new() { Kind = DatabaseAccessKind.Migration });

    private static Task<string[]> ConstraintsAsync(CorfedoDbContext db, CancellationToken ct) => db.Database.SqlQuery<string>($"""
        SELECT conname || ': ' || pg_get_constraintdef(oid) AS "Value"
        FROM pg_constraint
        WHERE connamespace = 'intelligence'::regnamespace
          AND contype = 'c' AND pg_get_constraintdef(oid) LIKE '%"Ecosystem"%'
        ORDER BY conname
        """).ToArrayAsync(ct);
}
