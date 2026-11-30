using Corfedo.Testing.Postgres;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Execution;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Data.Tests.Migrations;

[Trait("Category", "Integration")]
public sealed class IntegrationMigrationTests
{
    // The unanswered questions table is the renamed failures table; its constraints carry the names a database created from the model has.
    [Fact]
    public async Task A_migrated_database_names_the_unanswered_questions_constraints_as_a_database_created_from_the_model()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var migrated = await PostgresDatabase.CreateEmptyAsync();
        await using var created = await PostgresDatabase.CreateEmptyAsync();
        await using (var db = Context(migrated)) await db.Database.MigrateAsync(ct);
        await using (var db = Context(created)) await db.Database.EnsureCreatedAsync(ct);

        var expected = await ConstraintsAsync(created, ct);
        Assert.Contains("integration_inbound_unanswered_RecordedAt_not_null", expected);
        Assert.Equal(expected, await ConstraintsAsync(migrated, ct));
    }

    private static CorfedoDbContext Context(PostgresDatabase database) =>
        new(ProductDatabaseOptions.Create(database.ConnectionString), new() { Kind = DatabaseAccessKind.Migration });

    private static async Task<string[]> ConstraintsAsync(PostgresDatabase database, CancellationToken ct)
    {
        await using var db = Context(database);
        return await db.Database.SqlQuery<string>($"""
            SELECT conname AS "Value" FROM pg_constraint WHERE conrelid = 'channels.integration_inbound_unanswered'::regclass ORDER BY conname
            """).ToArrayAsync(ct);
    }
}
