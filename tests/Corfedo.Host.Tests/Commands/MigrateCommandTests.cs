using Corfedo.Host.Commands;
using Corfedo.Runtime.Persistence;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Npgsql;

namespace Corfedo.Host.Tests.Commands;

[Trait("Category", "Integration")]
public sealed class MigrateCommandTests
{
    private static Task<TestProcessResult> MigrateAsync(string connection, Dictionary<string, string> grants, params string[] options) =>
        TestProcess.RunAsync("dotnet", [typeof(OAuthAdministrationCommand).Assembly.Location, "migrate", .. options],
            new Dictionary<string, string>(grants) { ["CORFEDO_ConnectionStrings__Migration"] = connection }, "", TimeSpan.FromMinutes(3));

    [Fact]
    public async Task Migrate_applies_the_configured_role_grants_and_repeats_with_the_same_result()
    {
        await using var database = await PostgresDatabase.CreateEmptyAsync();
        string Role(string connection) => new NpgsqlConnectionStringBuilder(connection).Username!;
        var runtime = Role(await database.CreateConnectionAsync());
        var authentication = Role(await database.CreateConnectionAsync());

        var unconfigured = await MigrateAsync(database.ConnectionString, []);
        Assert.NotEqual(0, unconfigured.ExitCode);
        Assert.Contains("CORFEDO_Database__Grants__Runtime", unconfigured.Output);

        var grants = new Dictionary<string, string>
        {
            ["CORFEDO_Database__Grants__Runtime"] = runtime, ["CORFEDO_Database__Grants__Authentication"] = authentication,
            ["CORFEDO_Database__Grants__OAuthValidation"] = runtime
        };
        foreach (var run in new[] { "first", "repeated" })
        {
            var migrated = await MigrateAsync(database.ConnectionString, grants);
            Assert.True(migrated.ExitCode == 0, $"{run}: {migrated.Output}");
        }

        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        async Task<bool> Has(string role, string table, string privilege)
        {
            await using var command = new NpgsqlCommand("SELECT has_table_privilege(@role, @table, @privilege)", connection);
            command.Parameters.AddWithValue("role", role); command.Parameters.AddWithValue("table", table); command.Parameters.AddWithValue("privilege", privilege);
            return (bool)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
        }
        Assert.True(await Has(runtime, "catalog.repositories", "INSERT"));
        Assert.False(await Has(runtime, "system.\"__EFMigrationsHistory\"", "INSERT"));
        Assert.True(await Has(authentication, "identity.sessions", "INSERT"));
        Assert.False(await Has(authentication, "catalog.repositories", "SELECT"));
        Assert.False(await Has(authentication, "oauth.tokens", "UPDATE"));
    }

    [Fact]
    public async Task Migrate_reads_the_deployment_password_from_its_file_and_refuses_a_password_given_twice()
    {
        await using var database = await PostgresDatabase.CreateEmptyAsync();
        var deployment = new NpgsqlConnectionStringBuilder(database.ConnectionString);
        var password = deployment.Password!;
        var file = Path.Combine(Path.GetTempPath(), "corfedo-migration-password-" + Guid.NewGuid().ToString("N"));
        try
        {
            await File.WriteAllTextAsync(file, password + "\n", TestContext.Current.CancellationToken);
            var environment = new Dictionary<string, string>
            {
                ["CORFEDO_Database__Grants__Runtime"] = new NpgsqlConnectionStringBuilder(await database.CreateConnectionAsync()).Username!,
                ["CORFEDO_Database__PasswordFiles__Migration"] = file
            };

            var twice = await MigrateAsync(database.ConnectionString, environment);
            Assert.NotEqual(0, twice.ExitCode);
            Assert.Contains("ConnectionStrings:Migration", twice.Output);
            Assert.Contains("Database:PasswordFiles:Migration", twice.Output);
            Assert.DoesNotContain(password, twice.Output);

            deployment.Password = null;
            var migrated = await MigrateAsync(deployment.ConnectionString, environment);
            Assert.True(migrated.ExitCode == 0, migrated.Output);
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task Rolling_migrate_migrates_a_new_database_and_a_refusal_exits_3_with_one_line_and_changes_nothing()
    {
        await using var database = await PostgresDatabase.CreateEmptyAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        var grants = new Dictionary<string, string>
        {
            ["CORFEDO_Database__Grants__Runtime"] = new NpgsqlConnectionStringBuilder(await database.CreateConnectionAsync()).Username!
        };

        var rolled = await MigrateAsync(database.ConnectionString, grants, "--rolling");
        Assert.True(rolled.ExitCode == 0, rolled.Output);
        Assert.Equal($"Release {PlatformRelease.Current.Release} migrated the database; the product and work schemas and the database role grants are ready.",
            rolled.StandardOutput.TrimEnd('\n'));

        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await SchemaMigration.WriteReleaseAsync(connection, new("0.0.0-other", []), cancellationToken);
        async Task<string> StateAsync()
        {
            await using var command = new NpgsqlCommand("""
                SELECT (SELECT "Release" || ' ' || array_to_string("Starts", ',') FROM system.schema_release) || E'\n'
                    || (SELECT string_agg("MigrationId", ',' ORDER BY "MigrationId") FROM system."__EFMigrationsHistory")
                """, connection);
            return (string)(await command.ExecuteScalarAsync(cancellationToken))!;
        }
        var before = await StateAsync();

        var refused = await MigrateAsync(database.ConnectionString, grants, "--rolling");
        Assert.True(refused.ExitCode == 3, refused.Output);
        Assert.Equal("", refused.StandardOutput);
        Assert.Equal($"corfedo: The database was migrated by release 0.0.0-other, which release {PlatformRelease.Current.Release} does not run beside; "
            + $"release {PlatformRelease.Current.Release} cannot migrate it while Corfedo processes run. This update is a stopped update: stop every "
            + "Corfedo process, then run migrate without --rolling.", Assert.Single(refused.StandardError.TrimEnd('\n').Split('\n')));
        Assert.Equal(before, await StateAsync());

        await using (var newer = new NpgsqlCommand("""
            INSERT INTO system."__EFMigrationsHistory" ("MigrationId", "ProductVersion") VALUES ('99991231000000_Newer', '10.0.15')
            """, connection))
            await newer.ExecuteNonQueryAsync(cancellationToken);
        before = await StateAsync();
        var unknown = await MigrateAsync(database.ConnectionString, grants);
        Assert.True(unknown.ExitCode == 3, unknown.Output);
        Assert.Equal($"corfedo: The database was migrated by release 0.0.0-other, and it holds migrations release {PlatformRelease.Current.Release} does "
            + $"not have; release {PlatformRelease.Current.Release} cannot migrate this database.", Assert.Single(unknown.StandardError.TrimEnd('\n').Split('\n')));
        Assert.Equal(before, await StateAsync());
    }
}
