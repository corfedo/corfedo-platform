using Corfedo.Contracts.Execution;
using Corfedo.Testing.Postgres;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Runtime.Tests.Persistence;

[Trait("Category", "Integration")]
public sealed class SchemaTests
{
    [Fact]
    public async Task Ordered_migrations_repeat_and_runtime_credentials_only_validate()
    {
        await using var database = await PostgresDatabase.CreateEmptyAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaMigration.AssertCompatibleAsync(new(database.ConnectionString), timeout.Token));
        await SchemaMigration.ApplyAsync(new(database.ConnectionString), timeout.Token);
        await SchemaMigration.ApplyAsync(new(database.ConnectionString), timeout.Token);
        var runtime = await database.CreateRuntimeConnectionAsync();
        await SchemaMigration.AssertCompatibleAsync(new(runtime), timeout.Token);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => SchemaMigration.ApplyAsync(new(runtime), timeout.Token))).Code);
        await using var product = new CorfedoDbContext(ProductDatabaseOptions.Create(runtime), new() { Kind = DatabaseAccessKind.System });
        Assert.Equal(product.Database.GetMigrations(), await product.Database.GetAppliedMigrationsAsync(timeout.Token));
        await using var connection = new NpgsqlConnection(runtime);
        await connection.OpenAsync(timeout.Token);
        await using var schemas = connection.CreateCommand();
        schemas.CommandText = """
            SELECT to_regnamespace('ticker') IS NULL AND to_regclass('system.worker_jobs') IS NULL AND to_regclass('system.worker_processes') IS NULL
                AND to_regclass('work.jobs') IS NOT NULL
            """;
        Assert.True((bool)(await schemas.ExecuteScalarAsync(timeout.Token))!);
        await using var ddl = connection.CreateCommand();
        ddl.CommandText = "CREATE TABLE identity.unauthorized (id int)";
        var error = await Assert.ThrowsAsync<PostgresException>(() => ddl.ExecuteNonQueryAsync(timeout.Token));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    [Fact]
    public async Task The_compatibility_check_leaves_no_connection_open()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var runtime = await database.CreateRuntimeConnectionAsync();
        await SchemaMigration.AssertCompatibleAsync(new(runtime), timeout.Token);
        await using var admin = new NpgsqlConnection(database.ConnectionString);
        await admin.OpenAsync(timeout.Token);
        await using var open = admin.CreateCommand();
        open.CommandText = "SELECT count(*) FROM pg_stat_activity WHERE usename = @role";
        open.Parameters.AddWithValue("role", new NpgsqlConnectionStringBuilder(runtime).Username!);
        Assert.Equal(0L, (long)(await open.ExecuteScalarAsync(timeout.Token))!);
    }

    [Fact]
    public async Task Concurrent_deployments_serialize_on_database_lock()
    {
        await using var database = await PostgresDatabase.CreateEmptyAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await Task.WhenAll(SchemaMigration.ApplyAsync(new(database.ConnectionString), timeout.Token),
            SchemaMigration.ApplyAsync(new(database.ConnectionString), timeout.Token));
        await SchemaMigration.AssertCompatibleAsync(new(database.ConnectionString), timeout.Token);
    }
}
