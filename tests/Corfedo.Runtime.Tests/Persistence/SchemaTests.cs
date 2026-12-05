using Corfedo.Contracts.Execution;
using Corfedo.Testing.Postgres;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.System;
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
        var empty = await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaMigration.AssertCompatibleAsync(new(database.ConnectionString), timeout.Token));
        Assert.Equal($"The database records no release that migrated it; release {PlatformRelease.Current.Release} cannot run on it. "
            + $"Run migrate of release {PlatformRelease.Current.Release}.", empty.Message);
        await SchemaMigration.ApplyAsync(new(database.ConnectionString), timeout.Token);
        await SchemaMigration.ApplyAsync(new(database.ConnectionString), timeout.Token);
        var runtime = await database.CreateRuntimeConnectionAsync();
        await SchemaMigration.AssertCompatibleAsync(new(runtime), timeout.Token);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => SchemaMigration.ApplyAsync(new(runtime), timeout.Token))).Code);
        await using var product = new CorfedoDbContext(ProductDatabaseOptions.Create(runtime), new() { Kind = DatabaseAccessKind.System });
        Assert.Equal(product.Database.GetMigrations(), await product.Database.GetAppliedMigrationsAsync(timeout.Token));
        var recorded = await product.SchemaReleases.SingleAsync(timeout.Token);
        Assert.Equal(PlatformRelease.Current.Release, recorded.Release);
        Assert.Equal([PlatformRelease.Current.Release, .. PlatformRelease.Current.RunsBeside], recorded.Starts);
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

    [Fact]
    public async Task A_release_allowed_to_start_runs_on_the_longer_history_of_a_newer_release()
    {
        await using var database = await PostgresDatabase.CreateEmptyAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        var newer = new PlatformRelease("99.0.0", [PlatformRelease.Current.Release]);
        await SchemaMigration.ApplyAsync(new(database.ConnectionString), cancellationToken, newer);
        var runtime = await database.CreateRuntimeConnectionAsync();
        await SchemaMigration.AssertCompatibleAsync(new(runtime), cancellationToken, newer);
        await ExecuteAsync(database, """INSERT INTO system."__EFMigrationsHistory" ("MigrationId", "ProductVersion") VALUES ('99991231000000_Newer', '10.0.15')""",
            cancellationToken);

        await SchemaMigration.AssertCompatibleAsync(new(runtime), cancellationToken);
        var other = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SchemaMigration.AssertCompatibleAsync(new(runtime), cancellationToken, new PlatformRelease("98.0.0", [])));
        Assert.Equal($"The database was migrated by release 99.0.0 and allows releases 99.0.0, {PlatformRelease.Current.Release} to start; release 98.0.0 cannot run on it.",
            other.Message);
    }

    [Fact]
    public async Task A_build_of_the_recorded_release_starts_only_on_its_own_migrations()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        var runtime = await database.CreateRuntimeConnectionAsync();
        var refusal = $"The database was migrated by a build of release {PlatformRelease.Current.Release} whose migrations are not those of this "
            + "build; this build cannot run on it. ";

        // A build of the release with one more migration migrated the database.
        await ExecuteAsync(database, """INSERT INTO system."__EFMigrationsHistory" ("MigrationId", "ProductVersion") VALUES ('99991231000000_Newer', '10.0.15')""",
            cancellationToken);
        Assert.Equal(refusal + "Run the build that migrated the database.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaMigration.AssertCompatibleAsync(new(runtime), cancellationToken))).Message);

        // A build of the release without the newest migration migrated the database.
        await ExecuteAsync(database, """
            DELETE FROM system."__EFMigrationsHistory" WHERE "MigrationId" = '99991231000000_Newer';
            DELETE FROM system."__EFMigrationsHistory" WHERE "MigrationId" = (SELECT max("MigrationId") FROM system."__EFMigrationsHistory");
            """, cancellationToken);
        Assert.Equal(refusal + "Stop every Corfedo process, then run migrate of this build without --rolling.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaMigration.AssertCompatibleAsync(new(runtime), cancellationToken))).Message);
    }

    [Fact]
    public async Task A_release_that_is_not_allowed_to_start_is_refused()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        var runtime = await database.CreateRuntimeConnectionAsync();
        var older = new PlatformRelease("0.0.0-older", []);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaMigration.AssertCompatibleAsync(new(runtime), cancellationToken, older));
        Assert.Equal($"The database was migrated by release {PlatformRelease.Current.Release} and allows "
            + (PlatformRelease.Current.Starts.Count == 1 ? "release " : "releases ") + string.Join(", ", PlatformRelease.Current.Starts)
            + " to start; release 0.0.0-older cannot run on it.", refused.Message);
    }

    [Fact]
    public async Task A_database_without_the_recorded_release_refuses_every_start()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        var runtime = await database.CreateRuntimeConnectionAsync();
        await ExecuteAsync(database, "DELETE FROM system.schema_release", cancellationToken);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaMigration.AssertCompatibleAsync(new(runtime), cancellationToken));
        Assert.Equal($"The database records no release that migrated it; release {PlatformRelease.Current.Release} cannot run on it. "
            + $"Run migrate of release {PlatformRelease.Current.Release}.", refused.Message);
        await using var connection = new NpgsqlConnection(runtime);
        await connection.OpenAsync(cancellationToken);
        Assert.Null(await SchemaMigration.ReadReleaseAsync(connection, cancellationToken));
    }

    [Fact]
    public async Task A_database_without_the_release_table_reads_no_release()
    {
        await using var database = await PostgresDatabase.CreateEmptyAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        Assert.Null(await SchemaMigration.ReadReleaseAsync(connection, cancellationToken));
    }

    [Fact]
    public async Task A_history_that_does_not_begin_with_the_release_migrations_refuses_the_start()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        var runtime = await database.CreateRuntimeConnectionAsync();
        await using (var deployment = new NpgsqlConnection(database.ConnectionString))
        {
            await deployment.OpenAsync(cancellationToken);
            await SchemaMigration.WriteReleaseAsync(deployment, new("99.0.0", [PlatformRelease.Current.Release]), cancellationToken);
        }
        await ExecuteAsync(database, """
            DELETE FROM system."__EFMigrationsHistory" WHERE "MigrationId" = (SELECT min("MigrationId") FROM system."__EFMigrationsHistory");
            INSERT INTO system."__EFMigrationsHistory" ("MigrationId", "ProductVersion") VALUES ('99991231000000_Other', '10.0.15');
            """, cancellationToken);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaMigration.AssertCompatibleAsync(new(runtime), cancellationToken));
        var current = PlatformRelease.Current.Release;
        Assert.Equal($"The database was migrated by release 99.0.0 and allows release {current} to start, but its migrations do not begin "
            + $"with those of release {current}; release {current} cannot run on it.", refused.Message);
    }

    [Fact]
    public void A_release_does_not_run_beside_itself()
    {
        Assert.Throws<ArgumentException>(() => new PlatformRelease("1.2.3", ["1.2.2", "1.2.3"]));
        Assert.DoesNotContain(PlatformRelease.Current.Release, PlatformRelease.Current.RunsBeside);
        Assert.Equal(["1.2.3", "1.2.2"], new PlatformRelease("1.2.3", ["1.2.2"]).Starts);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" 1.2.3")]
    [InlineData("1.2.3 1.2.2")]
    [InlineData("1.2.3,1.2.2")]
    [InlineData("1.2.3\t")]
    public void A_release_with_white_space_or_a_comma_is_refused(string release)
    {
        Assert.Equal("release", Assert.Throws<ArgumentException>(() => new PlatformRelease(release, [])).ParamName);
        Assert.Equal("runsBeside", Assert.Throws<ArgumentException>(() => new PlatformRelease("1.3.0", ["1.2.0", release])).ParamName);
    }

    [Fact]
    public void A_release_within_the_limits_of_the_schema_release_record_is_accepted_and_one_beyond_them_is_refused()
    {
        var longest = new string('1', SchemaRelease.MaxReleaseBytes);
        Assert.Equal(longest, new PlatformRelease(longest, []).Release);
        Assert.Throws<ArgumentException>(() => new PlatformRelease(longest + "1", []));
        Assert.Throws<ArgumentException>(() => new PlatformRelease("1.0.0", [longest + "1"]));
        Assert.Throws<ArgumentException>(() => new PlatformRelease(new string('é', SchemaRelease.MaxReleaseBytes / 2 + 1), []));

        // Distinct releases of the given length that differ from the release they run beside.
        string[] Beside(int count, int length) => Enumerable.Range(0, count).Select(x => x.ToString("D3").PadLeft(length, '2')).ToArray();
        Assert.Equal(SchemaRelease.MaxStarts, new PlatformRelease(longest, Beside(SchemaRelease.MaxStarts - 1, 3)).Starts.Count);
        Assert.Throws<ArgumentException>(() => new PlatformRelease(longest, Beside(SchemaRelease.MaxStarts, 3)));
        Assert.Throws<ArgumentException>(() => new PlatformRelease(longest, Beside(SchemaRelease.MaxStarts - 1, SchemaRelease.MaxReleaseBytes)));
    }

    private static async Task ExecuteAsync(PostgresDatabase database, string sql, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
