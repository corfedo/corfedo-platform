using Corfedo.Runtime.Persistence;
using Corfedo.Testing.Postgres;
using Npgsql;

namespace Corfedo.Runtime.Tests.Persistence;

[Trait("Category", "Integration")]
public sealed class PostgresIsolationTests
{
    [Fact]
    public async Task Concurrent_clones_isolate_rows_grants_and_pool_cleanup()
    {
        var databases = await Task.WhenAll(PostgresDatabase.CreateAsync(), PostgresDatabase.CreateAsync());
        await using var first = databases[0];
        await using var second = databases[1];
        Assert.NotEqual(first.Name, second.Name);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await Task.WhenAll(SchemaMigration.AssertCompatibleAsync(new(first.ConnectionString), timeout.Token),
            SchemaMigration.AssertCompatibleAsync(new(second.ConnectionString), timeout.Token));
        var roles = await Task.WhenAll(first.CreateRuntimeConnectionAsync(), second.CreateRuntimeConnectionAsync());
        Assert.NotEqual(new NpgsqlConnectionStringBuilder(roles[0]).Username, new NpgsqlConnectionStringBuilder(roles[1]).Username);
        await using (var connection = new NpgsqlConnection(first.ConnectionString))
        {
            await connection.OpenAsync(timeout.Token);
            await using var seed = connection.CreateCommand();
            seed.CommandText = "INSERT INTO identity.tenants (\"TenantId\", \"Name\", \"Slug\", \"State\", \"BaseRepositoryRole\") VALUES (@id, 'isolated', 'isolated', 0, 0)";
            seed.Parameters.AddWithValue("id", Guid.NewGuid());
            await seed.ExecuteNonQueryAsync(timeout.Token);
        }
        await first.RevokeSessionReadsAsync(roles[0]);
        await using (var denied = new NpgsqlConnection(roles[0]))
        {
            await denied.OpenAsync(timeout.Token);
            await using var read = denied.CreateCommand();
            read.CommandText = "SELECT count(*) FROM identity.sessions";
            var error = await Assert.ThrowsAsync<PostgresException>(() => read.ExecuteScalarAsync(timeout.Token));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        }
        // Keep a pooled connection in the second database open while the first fixture clears its own pools and drops.
        await using var survivor = new NpgsqlConnection(roles[1]);
        await survivor.OpenAsync(timeout.Token);
        await first.DisposeAsync();
        await using var query = survivor.CreateCommand();
        query.CommandText = "SELECT count(*) FROM identity.sessions; SELECT count(*) FROM identity.tenants";
        await using var rows = await query.ExecuteReaderAsync(timeout.Token);
        Assert.True(await rows.ReadAsync(timeout.Token)); Assert.Equal(0, rows.GetInt64(0));
        Assert.True(await rows.NextResultAsync(timeout.Token));
        Assert.True(await rows.ReadAsync(timeout.Token)); Assert.Equal(0, rows.GetInt64(0));
    }
}
