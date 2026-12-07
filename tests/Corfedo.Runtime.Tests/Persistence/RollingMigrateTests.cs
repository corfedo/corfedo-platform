using System.Diagnostics;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Persistence;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Npgsql;

namespace Corfedo.Runtime.Tests.Persistence;

/// <summary>
/// <c>migrate</c> and <c>migrate --rolling</c> of releases N-1 to N+5 over one database. N+1 runs beside N, N beside N-1, and so on;
/// <see cref="Isolated"/> runs beside none. An extra row in the migration history acts as a migration of a newer release.
/// </summary>
[Trait("Category", "Integration")]
public sealed class RollingMigrateTests
{
    private static readonly PlatformRelease Previous = new("1.0.0", ["0.9.0"]);
    private static readonly PlatformRelease N = new("1.1.0", ["1.0.0"]);
    private static readonly PlatformRelease Next = new("1.2.0", ["1.1.0"]);
    private static readonly PlatformRelease AfterNext = new("1.3.0", ["1.2.0"]);
    private static readonly PlatformRelease PatchLine = new("1.6.0", ["1.1.0", "1.2.0", "1.3.0", "1.4.0", "1.5.0"]);
    private static readonly PlatformRelease Isolated = new("2.0.0", []);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Rolling_migrate_of_an_empty_database_migrates_it_and_records_the_release()
    {
        await using var database = await PostgresDatabase.CreateEmptyAsync();

        var result = await MigrateAsync(database, MigrateMode.Rolling, N);

        Assert.Equal(MigrateOutcome.Completed, result.Outcome);
        Assert.Equal("Release 1.1.0 migrated the database; the product and work schemas and the database role grants are ready.", result.Message);
        await AssertRowAsync(database, "1.1.0", ["1.1.0", "1.0.0"]);
        await SchemaMigration.AssertCompatibleAsync(new(database.ConnectionString), Ct, N);
    }

    [Fact]
    public async Task Rolling_migrate_refuses_a_database_with_migrations_and_no_release_table()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        await ExecuteAsync(database, "DROP TABLE system.schema_release");
        var before = await StateAsync(database);

        var result = await MigrateAsync(database, MigrateMode.Rolling, N);

        Assert.Equal(MigrateOutcome.Refused, result.Outcome);
        Assert.Equal("The database records no release that migrated it; release 1.1.0 cannot migrate it while Corfedo processes run. "
            + "This update is a stopped update: stop every Corfedo process, then run migrate without --rolling.", result.Message);
        Assert.Equal(before, await StateAsync(database));
        Assert.False(await ScalarAsync<bool>(database, "SELECT to_regclass('system.schema_release') IS NOT NULL"));
    }

    [Fact]
    public async Task Rolling_migrate_completes_a_first_migrate_that_stopped_before_it_recorded_the_release()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        await ExecuteAsync(database, "DELETE FROM system.schema_release");

        Assert.Equal(MigrateOutcome.Completed, (await MigrateAsync(database, MigrateMode.Rolling, N)).Outcome);

        await AssertRowAsync(database, "1.1.0", ["1.1.0", "1.0.0"]);
    }

    [Fact]
    public async Task The_next_release_rolls_over_a_completed_migrate_and_a_release_that_does_not_run_beside_it_is_refused()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var role = await RuntimeRoleAsync(database);
        await SchemaMigration.ApplyAsync(new(database.ConnectionString), Ct, N);
        var before = await StateAsync(database);

        var refused = await MigrateAsync(database, MigrateMode.Rolling, AfterNext, role);

        Assert.Equal(MigrateOutcome.Refused, refused.Outcome);
        Assert.Equal("The database was migrated by release 1.1.0, which release 1.3.0 does not run beside; release 1.3.0 cannot migrate it while "
            + "Corfedo processes run. This update is a stopped update: stop every Corfedo process, then run migrate without --rolling.",
            refused.Message);
        Assert.Equal(before, await StateAsync(database));

        Assert.Equal(MigrateOutcome.Completed, (await MigrateAsync(database, MigrateMode.Rolling, Next, role)).Outcome);
        await AssertRowAsync(database, "1.2.0", ["1.2.0", "1.1.0"]);
        Assert.NotEqual(before, await StateAsync(database));
    }

    [Fact]
    public async Task A_release_refuses_a_history_with_a_migration_it_does_not_have_and_rolls_over_it_unchanged_when_allowed_to_start()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var role = await RuntimeRoleAsync(database);
        await SchemaMigration.ApplyAsync(new(database.ConnectionString), Ct, Next);
        await ExecuteAsync(database, """INSERT INTO system."__EFMigrationsHistory" ("MigrationId", "ProductVersion") VALUES ('99991231000000_Newer', '10.0.15')""");
        var before = await StateAsync(database);

        var stopped = await MigrateAsync(database, MigrateMode.Stopped, N, role);
        Assert.Equal(MigrateOutcome.Refused, stopped.Outcome);
        Assert.Equal("The database was migrated by release 1.2.0, and it holds migrations release 1.1.0 does not have; release 1.1.0 cannot migrate "
            + "this database. Release 1.1.0 is allowed to start on the database as it is, without migrate.", stopped.Message);
        Assert.Equal(before, await StateAsync(database));

        var beside = await MigrateAsync(database, MigrateMode.Rolling, AfterNext, role);
        Assert.Equal(MigrateOutcome.Refused, beside.Outcome);
        Assert.Equal("The database was migrated by release 1.2.0, and it holds migrations release 1.3.0 does not have; release 1.3.0 cannot migrate "
            + "this database.", beside.Message);
        Assert.Equal(before, await StateAsync(database));

        var allowed = await MigrateAsync(database, MigrateMode.Rolling, N, role);
        Assert.Equal(MigrateOutcome.Unchanged, allowed.Outcome);
        Assert.Equal("The database was migrated by release 1.2.0, which allows release 1.1.0 to start; migrate --rolling leaves it unchanged.",
            allowed.Message);
        Assert.Equal(before, await StateAsync(database));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaMigration.ApplyAsync(new(database.ConnectionString), Ct, N));
    }

    [Fact]
    public async Task Rolling_migrate_refuses_a_newer_release_database_whose_migrations_do_not_begin_with_its_own()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var role = await RuntimeRoleAsync(database);
        await SchemaMigration.ApplyAsync(new(database.ConnectionString), Ct, Next);
        await ExecuteAsync(database, """
            DELETE FROM system."__EFMigrationsHistory" WHERE "MigrationId" = (SELECT min("MigrationId") FROM system."__EFMigrationsHistory");
            INSERT INTO system."__EFMigrationsHistory" ("MigrationId", "ProductVersion") VALUES ('99991231000000_Other', '10.0.15');
            """);
        var before = await StateAsync(database);

        var refused = await MigrateAsync(database, MigrateMode.Rolling, N, role);

        Assert.Equal(MigrateOutcome.Refused, refused.Outcome);
        Assert.Equal("The database was migrated by release 1.2.0, and it holds migrations release 1.1.0 does not have; release 1.1.0 cannot migrate "
            + "this database.", refused.Message);
        Assert.Equal(before, await StateAsync(database));
        await AssertStartRefusedAsync(database, N);
    }

    [Fact]
    public async Task Rolling_migrate_refuses_a_newer_release_database_that_lacks_migrations_of_its_own()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var role = await RuntimeRoleAsync(database);
        await SchemaMigration.ApplyAsync(new(database.ConnectionString), Ct, Next);
        await ExecuteAsync(database, NewestMigrationRemoved);
        var before = await StateAsync(database);

        var refused = await MigrateAsync(database, MigrateMode.Rolling, N, role);

        Assert.Equal(MigrateOutcome.Refused, refused.Outcome);
        Assert.Equal("The database was migrated by release 1.2.0, which release 1.1.0 does not run beside; release 1.1.0 cannot migrate it while "
            + "Corfedo processes run. This update is a stopped update: stop every Corfedo process, then run migrate without --rolling.",
            refused.Message);
        Assert.Equal(before, await StateAsync(database));
        await AssertStartRefusedAsync(database, N);
    }

    [Fact]
    public async Task A_build_does_not_roll_over_another_build_of_its_release_and_starts_after_a_failed_stopped_migrate_only_once_it_completes()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var role = await RuntimeRoleAsync(database);
        await SchemaMigration.ApplyAsync(new(database.ConnectionString), Ct, N);
        Assert.Equal(MigrateOutcome.Completed, (await MigrateAsync(database, MigrateMode.Rolling, N, role)).Outcome);
        await AssertRowAsync(database, "1.1.0", ["1.1.0", "1.0.0"]);
        await SchemaMigration.AssertCompatibleAsync(new(database.ConnectionString), Ct, N);

        // A build of release 1.1.0 without the migration that creates the release table, and the migrations after it, migrated the database.
        var removed = await ScalarAsync<string>(database, $"""
            SELECT string_agg(format('(%L, %L)', "MigrationId", "ProductVersion"), ', ') FROM system."__EFMigrationsHistory" WHERE "MigrationId" >= '{SchemaReleaseMigration}'
            """);
        await ExecuteAsync(database, $"""DELETE FROM system."__EFMigrationsHistory" WHERE "MigrationId" >= '{SchemaReleaseMigration}'""");
        var before = await StateAsync(database);

        var refused = await MigrateAsync(database, MigrateMode.Rolling, N, role);
        Assert.Equal(MigrateOutcome.Refused, refused.Outcome);
        Assert.Equal("The database was migrated by another build of release 1.1.0, and builds of one release do not run beside each other; this "
            + "build cannot migrate it while Corfedo processes run. This update is a stopped update: stop every Corfedo process, then run migrate "
            + "without --rolling.",
            refused.Message);
        Assert.Equal(before, await StateAsync(database));
        await AssertStartRefusedAsync(database, N);

        // The removed migration created the release table, which the database keeps, so the stopped migrate that applies it fails there.
        var applying = await Assert.ThrowsAsync<PostgresException>(() => MigrateAsync(database, MigrateMode.Stopped, N, role));
        Assert.Equal(PostgresErrorCodes.DuplicateTable, applying.SqlState);
        Assert.Contains("schema_release", applying.MessageText);
        await AssertRowAsync(database, "1.1.0", ["1.0.0"]);
        await AssertStartRefusedAsync(database, N);

        // The product migrations are this build's, and the grants and data steps of the failed migrate did not run.
        await ExecuteAsync(database, $"""INSERT INTO system."__EFMigrationsHistory" ("MigrationId", "ProductVersion") VALUES {removed}""");
        var refusedStart = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SchemaMigration.AssertCompatibleAsync(new(database.ConnectionString), Ct, N));
        Assert.Equal("The database was migrated by release 1.1.0 and allows release 1.0.0 to start; release 1.1.0 cannot run on it.",
            refusedStart.Message);

        Assert.Equal(MigrateOutcome.Completed, (await MigrateAsync(database, MigrateMode.Stopped, N, role)).Outcome);
        await AssertRowAsync(database, "1.1.0", ["1.1.0", "1.0.0"]);
        await SchemaMigration.AssertCompatibleAsync(new(database.ConnectionString), Ct, N);
    }

    [Fact]
    public async Task Rolling_migrate_over_an_interrupted_migrate_of_its_release_proceeds_only_when_it_runs_beside_every_release_that_may_start()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var role = await RuntimeRoleAsync(database);
        await SchemaMigration.ApplyAsync(new(database.ConnectionString), Ct, N);
        // A build of release 1.1.0 interrupted its migrate and left only release 1.0.0 allowed to start.
        await ExecuteAsync(database, """UPDATE system.schema_release SET "Starts" = ARRAY['1.0.0']""");
        var before = await StateAsync(database);

        var refused = await MigrateAsync(database, MigrateMode.Rolling, new("1.1.0", ["0.9.0"]), role);
        Assert.Equal(MigrateOutcome.Refused, refused.Outcome);
        Assert.Equal("The database was migrated by release 1.1.0, whose migrate did not complete; release 1.1.0 cannot migrate it while Corfedo "
            + "processes run. This update is a stopped update: stop every Corfedo process, then run migrate without --rolling.", refused.Message);
        Assert.Equal(before, await StateAsync(database));

        var beside = new PlatformRelease("1.1.0", ["1.0.0", "0.9.0"]);
        Assert.Equal(MigrateOutcome.Completed, (await MigrateAsync(database, MigrateMode.Rolling, beside, role)).Outcome);
        await AssertRowAsync(database, "1.1.0", ["1.1.0", "1.0.0", "0.9.0"]);
        await SchemaMigration.AssertCompatibleAsync(new(database.ConnectionString), Ct, beside);
    }

    [Fact]
    public async Task An_interrupted_migrate_of_a_release_that_runs_beside_none_lets_no_release_start_until_migrate_completes_it()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        await SchemaMigration.ApplyAsync(new(database.ConnectionString), Ct, N);

        await Assert.ThrowsAsync<InvalidOperationException>(() => MigrateAsync(database, MigrateMode.Stopped, Isolated, dataSteps: Interrupted));

        await AssertRowAsync(database, "2.0.0", []);
        await AssertStartRefusedAsync(database, N);
        await AssertStartRefusedAsync(database, Isolated);
        var rolling = await MigrateAsync(database, MigrateMode.Rolling, Isolated);
        Assert.Equal(MigrateOutcome.Refused, rolling.Outcome);
        Assert.Equal("The database was migrated by release 2.0.0, this release, and that migrate did not complete; run migrate of release 2.0.0 "
            + "without --rolling to complete it.", rolling.Message);
        await AssertRowAsync(database, "2.0.0", []);

        Assert.Equal(MigrateOutcome.Completed, (await MigrateAsync(database, MigrateMode.Stopped, Isolated)).Outcome);
        await AssertRowAsync(database, "2.0.0", ["2.0.0"]);
        await SchemaMigration.AssertCompatibleAsync(new(database.ConnectionString), Ct, Isolated);
    }

    [Fact]
    public async Task An_interrupted_rolling_migrate_lets_only_the_previous_release_start_until_it_is_run_again()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var role = await RuntimeRoleAsync(database);
        await SchemaMigration.ApplyAsync(new(database.ConnectionString), Ct, N);

        await Assert.ThrowsAsync<InvalidOperationException>(() => MigrateAsync(database, MigrateMode.Rolling, Next, role, Interrupted));

        await AssertRowAsync(database, "1.2.0", ["1.1.0"]);
        await SchemaMigration.AssertCompatibleAsync(new(database.ConnectionString), Ct, N);
        await AssertStartRefusedAsync(database, Next);
        var after = await MigrateAsync(database, MigrateMode.Rolling, AfterNext, role);
        Assert.Equal(MigrateOutcome.Refused, after.Outcome);
        Assert.Equal("The database was migrated by release 1.2.0, whose migrate did not complete; release 1.3.0 cannot migrate it while Corfedo "
            + "processes run. This update is a stopped update: stop every Corfedo process, then run migrate without --rolling.",
            after.Message);
        var interrupted = await StateAsync(database);
        Assert.Equal(MigrateOutcome.Unchanged, (await MigrateAsync(database, MigrateMode.Rolling, N, role)).Outcome);
        Assert.Equal(interrupted, await StateAsync(database));

        Assert.Equal(MigrateOutcome.Completed, (await MigrateAsync(database, MigrateMode.Rolling, Next, role)).Outcome);
        await AssertRowAsync(database, "1.2.0", ["1.2.0", "1.1.0"]);
        await SchemaMigration.AssertCompatibleAsync(new(database.ConnectionString), Ct, Next);
    }

    [Fact]
    public async Task A_release_that_runs_beside_several_rolls_over_the_oldest_and_over_an_interrupted_rolling_migrate_of_another()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        await SchemaMigration.ApplyAsync(new(database.ConnectionString), Ct, N);

        Assert.Equal(MigrateOutcome.Completed, (await MigrateAsync(database, MigrateMode.Rolling, PatchLine)).Outcome);
        await AssertRowAsync(database, "1.6.0", ["1.6.0", "1.1.0", "1.2.0", "1.3.0", "1.4.0", "1.5.0"]);

        await SchemaMigration.ApplyAsync(new(database.ConnectionString), Ct, N);
        await AssertRowAsync(database, "1.1.0", ["1.1.0", "1.0.0"]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => MigrateAsync(database, MigrateMode.Rolling, Next, dataSteps: Interrupted));
        await AssertRowAsync(database, "1.2.0", ["1.1.0"]);

        Assert.Equal(MigrateOutcome.Completed, (await MigrateAsync(database, MigrateMode.Rolling, PatchLine)).Outcome);
        await AssertRowAsync(database, "1.6.0", ["1.6.0", "1.1.0", "1.2.0", "1.3.0", "1.4.0", "1.5.0"]);
    }

    [Fact]
    public async Task The_previous_release_rolls_over_its_own_record_and_a_stopped_migrate_takes_over_any_record()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        await SchemaMigration.ApplyAsync(new(database.ConnectionString), Ct, Previous);

        Assert.Equal(MigrateOutcome.Completed, (await MigrateAsync(database, MigrateMode.Rolling, Previous)).Outcome);
        await AssertRowAsync(database, "1.0.0", ["1.0.0", "0.9.0"]);
        Assert.Equal(MigrateOutcome.Completed, (await MigrateAsync(database, MigrateMode.Stopped, AfterNext)).Outcome);
        await AssertRowAsync(database, "1.3.0", ["1.3.0", "1.2.0"]);
    }

    // The connection that holds the advisory lock reads the release table; EF Core and Corfedo Work open connections of their own.
    [Theory]
    [InlineData("system.schema_release", true)]
    [InlineData("work.schema_versions", false)]
    [InlineData("system.\"__EFMigrationsHistory\"", false)]
    public async Task Migrate_fails_after_the_lock_timeout_instead_of_waiting_behind_a_running_transaction(string table, bool onLockConnection)
    {
        await using var database = await PostgresDatabase.CreateAsync();
        await using var running = new NpgsqlConnection(database.ConnectionString);
        await running.OpenAsync(Ct);
        await using var transaction = await running.BeginTransactionAsync(Ct);
        await using (var hold = new NpgsqlCommand($"LOCK TABLE {table} IN ACCESS EXCLUSIVE MODE", running, transaction))
            await hold.ExecuteNonQueryAsync(Ct);
        var elapsed = Stopwatch.StartNew();

        var migrate = SchemaMigration.ApplyAsync(new(database.ConnectionString), Ct, N);
        await Eventual.UntilAsync(async () => await ScalarAsync<bool>(database, $"""
            SELECT EXISTS (SELECT FROM pg_locks AS waiting WHERE waiting.relation = to_regclass('{table}')
                AND NOT waiting.granted AND {(onLockConnection ? "" : "NOT ")}EXISTS (SELECT FROM pg_locks AS gate WHERE gate.pid = waiting.pid
                    AND gate.locktype = 'advisory' AND gate.granted AND gate.objsubid = 1
                    AND ((gate.classid::bigint << 32) | gate.objid::bigint) = {SchemaMigration.AdvisoryLock}))
            """), $"migrate waiting on {table}", TimeSpan.FromSeconds(30));
        var failed = await Assert.ThrowsAsync<PostgresException>(() => migrate);

        Assert.Equal(PostgresErrorCodes.LockNotAvailable, failed.SqlState);
        Assert.InRange(elapsed.Elapsed, TimeSpan.FromSeconds(SchemaMigration.LockTimeoutSeconds - 1), TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Migrate_waits_for_the_advisory_lock_longer_than_the_lock_timeout()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        await using var other = new NpgsqlConnection(database.ConnectionString);
        await other.OpenAsync(Ct);
        await using var gate = new NpgsqlCommand("SELECT pg_advisory_lock(@key)", other);
        gate.Parameters.AddWithValue("key", SchemaMigration.AdvisoryLock);
        await gate.ExecuteNonQueryAsync(Ct);

        var migrate = SchemaMigration.ApplyAsync(new(database.ConnectionString), Ct, N);
        await Eventual.UntilAsync(async () => await ScalarAsync<bool>(database, """
            SELECT EXISTS (SELECT FROM pg_locks WHERE locktype = 'advisory' AND NOT granted
                AND database = (SELECT oid FROM pg_database WHERE datname = current_database()))
            """), "migrate waiting for the advisory lock", TimeSpan.FromSeconds(30));
        await Task.Delay(TimeSpan.FromSeconds(SchemaMigration.LockTimeoutSeconds + 1), Ct);
        Assert.False(migrate.IsCompleted);
        gate.CommandText = "SELECT pg_advisory_unlock(@key)";
        await gate.ExecuteNonQueryAsync(Ct);

        await migrate;
        await AssertRowAsync(database, "1.1.0", ["1.1.0", "1.0.0"]);
    }

    // The migration that creates system.schema_release.
    private const string SchemaReleaseMigration = "20261205104833_SchemaRelease";

    // The migration history of a build without the newest migration.
    private const string NewestMigrationRemoved =
        """DELETE FROM system."__EFMigrationsHistory" WHERE "MigrationId" = (SELECT max("MigrationId") FROM system."__EFMigrationsHistory")""";

    private static Task Interrupted(CorfedoDbContext product, CancellationToken cancellationToken) =>
        Task.FromException(new InvalidOperationException("The data steps were interrupted."));

    private static Task<MigrateResult> MigrateAsync(PostgresDatabase database, MigrateMode mode, PlatformRelease release, string? runtimeRole = null,
        Func<CorfedoDbContext, CancellationToken, Task>? dataSteps = null) =>
        SchemaMigration.MigrateAsync(new(database.ConnectionString), mode, runtimeRole is null ? [] : [(GrantSet.Runtime, runtimeRole)], dataSteps, Ct,
            release);

    // A runtime role that lacks one privilege of its grant set, so a migrate that applies grants changes them.
    private static async Task<string> RuntimeRoleAsync(PostgresDatabase database)
    {
        var role = new NpgsqlConnectionStringBuilder(await database.CreateRuntimeConnectionAsync()).Username!;
        await ExecuteAsync(database, $"""REVOKE SELECT ON catalog.repositories FROM "{role}" """);
        return role;
    }

    private static async Task AssertStartRefusedAsync(PostgresDatabase database, PlatformRelease release) =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => SchemaMigration.AssertCompatibleAsync(new(database.ConnectionString), Ct, release));

    private static async Task AssertRowAsync(PostgresDatabase database, string release, string[] starts)
    {
        var row = await RowAsync(database);
        Assert.Equal(release, row?.Release);
        Assert.Equal(starts, row?.Starts);
    }

    private static async Task<SchemaRelease?> RowAsync(PostgresDatabase database)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(Ct);
        return await SchemaMigration.ReadReleaseAsync(connection, Ct);
    }

    // The recorded release, the migration history and every privilege on the database's schemas and relations.
    private static async Task<string> StateAsync(PostgresDatabase database)
    {
        var row = await RowAsync(database);
        return $"{row?.Release} [{string.Join(", ", row?.Starts ?? [])}]\n" + await ScalarAsync<string>(database, """
            SELECT (SELECT string_agg("MigrationId", ',' ORDER BY "MigrationId") FROM system."__EFMigrationsHistory") || E'\n'
                || (SELECT string_agg(nspname || '=' || coalesce(array_to_string(nspacl, ' '), ''), E'\n' ORDER BY nspname) FROM pg_namespace) || E'\n'
                || (SELECT string_agg(c.oid::regclass::text || '=' || coalesce(array_to_string(c.relacl, ' '), ''), E'\n' ORDER BY c.oid::regclass::text)
                    FROM pg_class AS c JOIN pg_namespace AS n ON n.oid = c.relnamespace
                    WHERE c.relkind IN ('r', 'p', 'S', 'v') AND n.nspname NOT IN ('pg_catalog', 'information_schema'))
            """);
    }

    private static async Task<T> ScalarAsync<T>(PostgresDatabase database, string sql)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task ExecuteAsync(PostgresDatabase database, string sql)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
