using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Work.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Runtime.Persistence;

public static class SchemaMigration
{
    // A session lock spans the product and work schema owners and their commits.
    public const long AdvisoryLock = 0x436F726665646F;
    public static async Task ApplyAsync(DatabaseLogin login, CancellationToken cancellationToken)
    {
        await using var dataSource = DatabasePools.Unpooled(login, ProductDatabaseOptions.ConnectionString);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await RequireDeploymentCredentialAsync(connection, "Migrate", cancellationToken);
        await using var gate = connection.CreateCommand();
        gate.CommandText = "SELECT pg_advisory_lock(@key)";
        gate.Parameters.AddWithValue("key", AdvisoryLock);
        gate.CommandTimeout = 120;
        await gate.ExecuteNonQueryAsync(cancellationToken);
        try
        {
            await using var product = new CorfedoDbContext(ProductDatabaseOptions.Create(dataSource),
                new() { Kind = DatabaseAccessKind.Migration });
            await product.Database.MigrateAsync(cancellationToken);
            await ApplyWorkAsync(login, [], cancellationToken);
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
    /// any other it held; Work serializes concurrent migrations under its own lock.
    /// </summary>
    public static async Task ApplyWorkAsync(DatabaseLogin login, IReadOnlyList<string> runtimeRoles, CancellationToken cancellationToken)
    {
        await using var dataSource = DatabasePools.Unpooled(login);
        await PostgreSqlWorkSchema.MigrateAsync(dataSource, DurableWork.Schema, runtimeRoles, cancellationToken);
    }

    /// <summary>
    /// Confirms the product schema matches this release; Corfedo Work verifies its own schema where a process composes it. The schema is read
    /// on one unpooled connection, so the check leaves no pool outside the process's connection budget.
    /// </summary>
    public static async Task AssertCompatibleAsync(DatabaseLogin login, CancellationToken cancellationToken)
    {
        await using var once = DatabasePools.Unpooled(login, configured => ProductDatabaseOptions.ConnectionString(DatabasePools.Named(configured, "corfedo-startup")));
        await using var product = new CorfedoDbContext(ProductDatabaseOptions.Create(once),
            new() { Kind = DatabaseAccessKind.System });
        await AssertHistoryAsync(product, cancellationToken);
    }

    private static async Task AssertHistoryAsync(DbContext context, CancellationToken cancellationToken)
    {
        var expected = context.Database.GetMigrations().ToArray();
        var applied = (await context.Database.GetAppliedMigrationsAsync(cancellationToken)).ToArray();
        if (expected.Length == 0 || !expected.SequenceEqual(applied))
            throw new InvalidOperationException("Database schema does not match this release. Run the deployment migrate command.");
    }
}
