using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.System;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Work.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Runtime.Persistence;

/// <summary>How <c>migrate</c> runs.</summary>
public enum MigrateMode
{
    /// <summary>Every platform process is stopped.</summary>
    Stopped,
    /// <summary>The processes of the previous release keep running (<c>migrate --rolling</c>).</summary>
    Rolling
}

/// <summary>What a <c>migrate</c> run did.</summary>
public enum MigrateOutcome
{
    /// <summary>The database is migrated to this release.</summary>
    Completed,
    /// <summary>A newer release migrated the database and allows this release to start; nothing changed.</summary>
    Unchanged,
    /// <summary>This release does not migrate the database in this mode; nothing changed.</summary>
    Refused
}

/// <summary>The outcome of a <c>migrate</c> run and the one line that tells the operator about it.</summary>
public sealed record MigrateResult
{
    public required MigrateOutcome Outcome { get; init; }
    public required string Message { get; init; }
}

public static class SchemaMigration
{
    // A session lock spans the product and work schema owners and their commits.
    public const long AdvisoryLock = 0x436F726665646F;

    /// <summary>
    /// The <c>lock_timeout</c> of every connection <c>migrate</c> opens, in seconds. A schema change that waits longer behind a running
    /// process fails <c>migrate</c>, which is then run again, instead of holding every later statement on the table in the lock queue. The
    /// wait for <see cref="AdvisoryLock"/> is not limited by it.
    /// </summary>
    public const int LockTimeoutSeconds = 5;

    // Runs on every connection of migrate when it opens; a statement rather than a startup option, so connection poolers in session mode
    // keep it.
    private static readonly string SetLockTimeout = $"SET lock_timeout = '{LockTimeoutSeconds}s'";

    /// <summary>
    /// <c>migrate</c> in <paramref name="mode"/> for <paramref name="release"/> (this binary's by default), all under
    /// <see cref="AdvisoryLock"/>: it checks the deployment credential, decides whether the release may migrate the database, records the
    /// release with only the releases it runs beside allowed to start when the database records another release or lacks migrations of
    /// this build, applies the product migrations, Corfedo Work's schema, the <paramref name="grants"/> and <paramref name="dataSteps"/>,
    /// and last records the release with itself and the releases it runs beside allowed to start. A failure leaves the record as it was
    /// before the product migrations; a refusal changes nothing.
    /// <list type="bullet">
    /// <item>Every run that proceeds needs the applied migrations to be the release's migrations or their beginning.</item>
    /// <item><see cref="MigrateMode.Rolling"/> proceeds on a database without a recorded release when it has no migrations or has the
    /// release table (a first <c>migrate</c> that stopped part way); on one this release migrated when that <c>migrate</c> was interrupted
    /// while some release, and only releases this one runs beside, may start, or completed with the migrations this binary has, since
    /// builds of one release do not run beside each other; on one a release this release runs beside migrated when that release's
    /// <c>migrate</c> completed or only releases this one runs beside may start. On a database a newer release migrated that allows
    /// this release to start, it changes nothing (<see cref="MigrateOutcome.Unchanged"/>) when the applied migrations are the release's
    /// or begin with them. It refuses every other database.</item>
    /// </list>
    /// Every connection sets <see cref="LockTimeoutSeconds"/> when it opens, also the ones EF Core and Corfedo Work open from the data source.
    /// </summary>
    public static async Task<MigrateResult> MigrateAsync(DatabaseLogin login, MigrateMode mode, IEnumerable<(GrantSet Set, string Role)> grants,
        Func<CorfedoDbContext, CancellationToken, Task>? dataSteps, CancellationToken cancellationToken, PlatformRelease? release = null)
    {
        var own = release ?? PlatformRelease.Current;
        await using var dataSource = DatabasePools.Unpooled(login, ProductDatabaseOptions.ConnectionString, SetLockTimeout);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await RequireDeploymentCredentialAsync(connection, "Migrate", cancellationToken);
        await LockAsync(connection, cancellationToken);
        try
        {
            await using (var product = new CorfedoDbContext(ProductDatabaseOptions.Create(dataSource), new() { Kind = DatabaseAccessKind.Migration }))
            {
                var expected = product.Database.GetMigrations().ToArray();
                var applied = (await product.Database.GetAppliedMigrationsAsync(cancellationToken)).ToArray();
                var (table, row) = await ReadStateAsync(connection, cancellationToken);
                if (Decide(mode, own, table, row, applied, expected) is { } decided) return decided;

                // While this build has migrations to apply, the record stops allowing this release to start, so a failed run admits no
                // process of it; a repeated migrate with nothing to apply keeps the record, so processes of this build can restart.
                if (row is not null && (row.Release != own.Release || applied.Length < expected.Length))
                    await WriteAsync(connection, own.Release, row.Starts.Where(x => own.RunsBeside.Contains(x, StringComparer.Ordinal)).ToArray(),
                        cancellationToken);
                await product.Database.MigrateAsync(cancellationToken);
            }

            await ApplyWorkAsync(dataSource, [], cancellationToken);
            await DatabaseGrants.ApplyOverAsync(dataSource, grants, cancellationToken);
            if (dataSteps is not null)
            {
                await using var data = new CorfedoDbContext(ProductDatabaseOptions.Create(dataSource), new() { Kind = DatabaseAccessKind.Migration });
                await dataSteps(data, cancellationToken);
            }

            await WriteReleaseAsync(connection, own, cancellationToken);
            return Result(MigrateOutcome.Completed,
                $"Release {own.Release} migrated the database; the product and work schemas and the database role grants are ready.");
        }
        finally
        {
            // Pooled sessions must not retain the lock after a cancelled migration.
            await using var unlock = connection.CreateCommand();
            unlock.CommandText = "SELECT pg_advisory_unlock(@key)";
            unlock.Parameters.AddWithValue("key", AdvisoryLock);
            await unlock.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Applies the product migrations and Corfedo Work's schema and records <paramref name="release"/> (this binary's by default) as
    /// <see cref="MigrateAsync"/> does with every process stopped, without grants and data steps.
    /// </summary>
    /// <exception cref="InvalidOperationException">The release does not migrate the database.</exception>
    public static async Task ApplyAsync(DatabaseLogin login, CancellationToken cancellationToken, PlatformRelease? release = null)
    {
        var result = await MigrateAsync(login, MigrateMode.Stopped, [], null, cancellationToken, release);
        if (result.Outcome == MigrateOutcome.Refused) throw new InvalidOperationException(result.Message);
    }

    // Decides whether migrate proceeds: null when it does, otherwise the outcome, which changes nothing.
    private static MigrateResult? Decide(MigrateMode mode, PlatformRelease own, bool table, SchemaRelease? row, string[] applied, string[] expected)
    {
        bool Beside(string release) => own.RunsBeside.Contains(release, StringComparer.Ordinal);
        if (mode == MigrateMode.Rolling)
        {
            if (row is null)
            {
                // Proceeds on a first installation, and on a first migrate that stopped part way, where no process can start; refuses a
                // database of a release without the release table.
                if (applied.Length > 0 && !table) return RefusedRolling(row, own, "");
            }
            else if (row.Release == own.Release)
            {
                // No release may start: a stopped update of this release was interrupted.
                if (row.Starts.Length == 0)
                    return Result(MigrateOutcome.Refused, $"The database was migrated by release {own.Release}, this release, and that migrate did not "
                        + $"complete; run migrate of release {own.Release} without --rolling to complete it.");
                // An interrupted migrate of this release, possibly of another build, which may list releases this build does not run beside.
                if (!row.Starts.Contains(own.Release, StringComparer.Ordinal) && !row.Starts.All(Beside))
                    return RefusedRolling(row, own, ", whose migrate did not complete");
                // A completed migrate of this release left migrations of this build unapplied: another build of the release ran it.
                if (row.Starts.Contains(own.Release, StringComparer.Ordinal) && applied.Length < expected.Length && Continues(applied, expected))
                    return Result(MigrateOutcome.Refused, $"The database was migrated by another build of release {own.Release}, and builds of one "
                        + $"release do not run beside each other; this build cannot migrate it while Corfedo processes run. {StoppedUpdate}");
            }
            else if (Beside(row.Release))
            {
                // Proceeds when that release's migrate completed, or when it was interrupted and only releases this one runs beside may start.
                if (!row.Starts.Contains(row.Release, StringComparer.Ordinal) && (row.Starts.Length == 0 || !row.Starts.All(Beside)))
                    return RefusedRolling(row, own, ", whose migrate did not complete");
            }
            else
            {
                var allowed = row.Starts.Contains(own.Release, StringComparer.Ordinal);
                // A newer release migrated the database and still lets this release start on its migrations.
                if (allowed && MayStart(row, own, applied, expected))
                    return Result(MigrateOutcome.Unchanged,
                        $"The database was migrated by release {row.Release}, which allows release {own.Release} to start; migrate --rolling leaves it unchanged.");
                // A history this release does not continue falls through to the refusal below, as in a stopped update.
                if (!allowed || Continues(applied, expected))
                    return RefusedRolling(row, own, $", which release {own.Release} does not run beside");
            }
        }

        // The database has migrations this release does not know, or another history.
        if (!Continues(applied, expected))
            return Result(MigrateOutcome.Refused, $"{Migrated(row)}, and it holds migrations release {own.Release} does not have; "
                + $"release {own.Release} cannot migrate this database."
                + (row is not null && row.Starts.Contains(own.Release, StringComparer.Ordinal) && MayStart(row, own, applied, expected)
                    ? $" Release {own.Release} is allowed to start on the database as it is, without migrate." : ""));
        return null;
    }

    // Whether the applied migrations let a process of the release start on a database with this record: the release's own migrations when
    // the record names the release, since builds of one release do not run beside each other, and otherwise those or their beginning.
    private static bool MayStart(SchemaRelease row, PlatformRelease release, string[] applied, string[] expected) => row.Release == release.Release
        ? expected.Length > 0 && applied.SequenceEqual(expected, StringComparer.Ordinal)
        : BeginsWith(applied, expected);

    // Whether the applied migrations are the release's own or begin with them.
    private static bool BeginsWith(string[] applied, string[] expected) => expected.Length > 0 && applied.Length >= expected.Length
        && applied.Take(expected.Length).SequenceEqual(expected, StringComparer.Ordinal);

    // Whether the applied migrations are the release's own or their beginning, so the release can migrate the database.
    private static bool Continues(string[] applied, string[] expected) => expected.Length > 0 && applied.Length <= expected.Length
        && applied.SequenceEqual(expected.Take(applied.Length), StringComparer.Ordinal);

    private const string StoppedUpdate = "This update is a stopped update: stop every Corfedo process, then run migrate without --rolling.";

    private static MigrateResult RefusedRolling(SchemaRelease? row, PlatformRelease own, string reason) =>
        Result(MigrateOutcome.Refused, $"{Migrated(row)}{reason}; release {own.Release} cannot migrate it while Corfedo processes run. {StoppedUpdate}");

    private static MigrateResult Result(MigrateOutcome outcome, string message) => new() { Outcome = outcome, Message = message };

    private static string Migrated(SchemaRelease? row) =>
        row is null ? "The database records no release that migrated it" : $"The database was migrated by release {row.Release}";

    // The wait for the advisory lock is limited by the command timeout alone; the connection's lock_timeout is set again once it is held.
    private static async Task LockAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var gate = connection.CreateCommand();
        gate.CommandText = "SET lock_timeout = 0";
        await gate.ExecuteNonQueryAsync(cancellationToken);
        gate.CommandText = "SELECT pg_advisory_lock(@key)";
        gate.Parameters.AddWithValue("key", AdvisoryLock);
        gate.CommandTimeout = 120;
        await gate.ExecuteNonQueryAsync(cancellationToken);
        gate.Parameters.Clear();
        gate.CommandText = SetLockTimeout;
        await gate.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Refuses <paramref name="command"/> unless the login may create objects in the database, which the deployment credential may and the
    /// runtime credentials may not. Checked on one unpooled connection.
    /// </summary>
    public static async Task RequireDeploymentCredentialAsync(DatabaseLogin login, string command, CancellationToken cancellationToken)
    {
        await using var dataSource = DatabasePools.Unpooled(login, configured => DatabasePools.Named(configured, "corfedo-startup"));
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await RequireDeploymentCredentialAsync(connection, command, cancellationToken);
    }

    private static async Task RequireDeploymentCredentialAsync(NpgsqlConnection connection, string command, CancellationToken cancellationToken)
    {
        await using var permission = connection.CreateCommand();
        permission.CommandText = "SELECT has_database_privilege(current_user, current_database(), 'CREATE')";
        if (await permission.ExecuteScalarAsync(cancellationToken) is not true)
            throw new OperationFailure(FailureCode.PermissionDenied, $"{command} requires the deployment database credential; runtime credentials cannot run it.");
    }

    /// <summary>
    /// Applies Corfedo Work's framework schema (<see cref="DurableWork.Schema"/>) and gives each runtime role its runtime privileges there, revoking
    /// any other it held; Work serializes concurrent migrations under its own lock and opens its connection from <paramref name="dataSource"/>.
    /// </summary>
    internal static Task ApplyWorkAsync(NpgsqlDataSource dataSource, IReadOnlyList<string> runtimeRoles, CancellationToken cancellationToken) =>
        PostgreSqlWorkSchema.MigrateAsync(dataSource, DurableWork.Schema, runtimeRoles, cancellationToken);

    /// <summary>
    /// Records on <paramref name="connection"/>, which holds the deployment credential, that <paramref name="release"/> migrated the database
    /// and that it and the releases it runs beside may start (<see cref="SchemaRelease"/>).
    /// </summary>
    public static Task WriteReleaseAsync(NpgsqlConnection connection, PlatformRelease release, CancellationToken cancellationToken) =>
        WriteAsync(connection, release.Release, release.Starts.ToArray(), cancellationToken);

    private static async Task WriteAsync(NpgsqlConnection connection, string release, string[] starts, CancellationToken cancellationToken)
    {
        await using var write = connection.CreateCommand();
        write.CommandText = """
            INSERT INTO system.schema_release ("Id", "Release", "Starts") VALUES (1, @release, @starts)
            ON CONFLICT ("Id") DO UPDATE SET "Release" = excluded."Release", "Starts" = excluded."Starts"
            """;
        write.Parameters.AddWithValue("release", release);
        write.Parameters.AddWithValue("starts", starts);
        await write.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// The release that migrated the database and the releases allowed to start, read on <paramref name="connection"/>; null when
    /// <c>migrate</c> has not recorded them, also on a database without the table.
    /// </summary>
    public static async Task<SchemaRelease?> ReadReleaseAsync(NpgsqlConnection connection, CancellationToken cancellationToken) =>
        (await ReadStateAsync(connection, cancellationToken)).Row;

    // Whether the release table exists, and its row.
    private static async Task<(bool Table, SchemaRelease? Row)> ReadStateAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var read = connection.CreateCommand();
        read.CommandText = "SELECT to_regclass('system.schema_release') IS NOT NULL";
        if (await read.ExecuteScalarAsync(cancellationToken) is not true) return (false, null);
        read.CommandText = """SELECT "Release", "Starts" FROM system.schema_release WHERE "Id" = 1""";
        await using var reader = await read.ExecuteReaderAsync(cancellationToken);
        return (true, await reader.ReadAsync(cancellationToken)
            ? new() { Release = reader.GetString(0), Starts = reader.GetFieldValue<string[]>(1) }
            : null);
    }

    /// <summary>
    /// Confirms this process may start on the database: <paramref name="release"/> (this binary's by default) is among the releases allowed
    /// to start, and its migrations are the applied ones, or their beginning when the database records another release. Corfedo Work
    /// verifies its own schema where a process composes it. The check runs on one unpooled connection, so it leaves no pool outside the
    /// process's connection budget.
    /// </summary>
    public static async Task AssertCompatibleAsync(DatabaseLogin login, CancellationToken cancellationToken, PlatformRelease? release = null)
    {
        await using var once = DatabasePools.Unpooled(login, configured => ProductDatabaseOptions.ConnectionString(DatabasePools.Named(configured, "corfedo-startup")));
        await using var product = new CorfedoDbContext(ProductDatabaseOptions.Create(once),
            new() { Kind = DatabaseAccessKind.System });
        await product.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await AssertHistoryAsync(product, release ?? PlatformRelease.Current, cancellationToken);
        }
        finally
        {
            await product.Database.CloseConnectionAsync();
        }
    }

    private static async Task AssertHistoryAsync(DbContext context, PlatformRelease release, CancellationToken cancellationToken)
    {
        var expected = context.Database.GetMigrations().ToArray();
        if (expected.Length == 0) throw new InvalidOperationException($"Release {release.Release} carries no migrations, so it cannot run on a database.");
        var recorded = await ReadReleaseAsync((NpgsqlConnection)context.Database.GetDbConnection(), cancellationToken)
            ?? throw new InvalidOperationException($"The database records no release that migrated it; release {release.Release} cannot run on it. "
                + $"Run migrate of release {release.Release}.");
        if (!recorded.Starts.Contains(release.Release, StringComparer.Ordinal))
            throw new InvalidOperationException($"The database was migrated by release {recorded.Release} and allows "
                + recorded.Starts.Length switch { 0 => "no release", 1 => "release ", _ => "releases " } + string.Join(", ", recorded.Starts)
                + $" to start; release {release.Release} cannot run on it.");
        var applied = (await context.Database.GetAppliedMigrationsAsync(cancellationToken)).ToArray();
        if (recorded.Release == release.Release && !MayStart(recorded, release, applied, expected))
            throw new InvalidOperationException($"The database was migrated by a build of release {recorded.Release} whose migrations are not those "
                + "of this build; this build cannot run on it. " + (Continues(applied, expected)
                    ? "Stop every Corfedo process, then run migrate of this build without --rolling."
                    : "Run the build that migrated the database."));
        if (!MayStart(recorded, release, applied, expected))
            throw new InvalidOperationException($"The database was migrated by release {recorded.Release} and allows release {release.Release} to "
                + $"start, but its migrations do not begin with those of release {release.Release}; release {release.Release} cannot run on it.");
    }
}
