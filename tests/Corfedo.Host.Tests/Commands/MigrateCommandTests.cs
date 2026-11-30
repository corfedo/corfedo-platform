using Corfedo.Host.Commands;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Npgsql;

namespace Corfedo.Host.Tests.Commands;

[Trait("Category", "Integration")]
public sealed class MigrateCommandTests
{
    private static Task<TestProcessResult> MigrateAsync(string connection, Dictionary<string, string> grants) =>
        TestProcess.RunAsync("dotnet", [typeof(OAuthAdministrationCommand).Assembly.Location, "migrate"],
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
}
