using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Execution;
using Corfedo.Testing.Postgres;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Data.Tests.Context;

[Trait("Category", "Integration")]
public sealed class AutoPrepareRecoveryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // One pooled connection; the statement's first execution prepares it. Division by zero fails it during Bind, before
    // PostgreSQL describes its rows, which leaves Npgsql 10.0.3 with a prepared statement it cannot read.
    [Fact]
    public async Task A_statement_that_fails_while_auto_preparing_runs_again_on_the_pooled_connection()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var connection = new NpgsqlConnectionStringBuilder(database.ConnectionString) { MaxPoolSize = 1, AutoPrepareMinUsages = 1 }.ConnectionString;
        var options = ProductDatabaseOptions.Create(connection);
        async Task<int[]> Run(int divisor)
        {
            await using var db = new CorfedoDbContext(options, new() { Kind = DatabaseAccessKind.System });
            return await db.Database.SqlQuery<int>($"SELECT x AS \"Value\" FROM generate_series(1, 3) x WHERE 1 / {divisor} = 1").ToArrayAsync(Ct);
        }

        Assert.Equal("22012", (await Assert.ThrowsAsync<PostgresException>(() => Run(0))).SqlState);
        var rows = await Run(1);
        Assert.Equal(new[] { 1, 2, 3 }, rows);
    }
}
