using Corfedo.Runtime.Persistence;
using Corfedo.Testing.Postgres;
using Npgsql;

namespace Corfedo.Runtime.Tests.Persistence;

[Trait("Category", "Integration")]
public sealed class DatabaseGrantsTests
{
    [Fact]
    public async Task Applying_grants_again_removes_privileges_the_templates_do_not_hold()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        var upgraded = Role(await database.CreateConnectionAsync(GrantSet.Runtime, GrantSet.Webhooks));
        var fresh = Role(await database.CreateConnectionAsync(GrantSet.Runtime));
        await ExecuteAsync(database, $"""
            GRANT DELETE ON system.recovery_capabilities TO "{upgraded}";
            GRANT INSERT ("Purpose") ON secrets.installation_envelopes TO "{upgraded}";
            GRANT USAGE ON SCHEMA public TO "{upgraded}";
            """, cancellationToken);
        Assert.Contains("table system.recovery_capabilities DELETE", await PrivilegesAsync(database, upgraded, cancellationToken));

        await DatabaseGrants.ApplyAsync(new(database.ConnectionString), [(GrantSet.Runtime, upgraded)], cancellationToken);

        var reconciled = await PrivilegesAsync(database, upgraded, cancellationToken);
        Assert.Equal(await PrivilegesAsync(database, fresh, cancellationToken), reconciled.Where(x => x != "schema public USAGE"));
        Assert.Contains("schema public USAGE", reconciled);
    }

    [Fact]
    public async Task Runtime_logins_read_the_recorded_release_and_only_the_deployment_credential_writes_it()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var runtime = new NpgsqlConnection(await database.CreateRuntimeConnectionAsync());
        await runtime.OpenAsync(cancellationToken);
        Assert.Equal(PlatformRelease.Current.Release, (await SchemaMigration.ReadReleaseAsync(runtime, cancellationToken))?.Release);
        foreach (var write in new[]
                 {
                     """INSERT INTO system.schema_release ("Id", "Release", "Starts") VALUES (1, '0.0.0', '{}') ON CONFLICT DO NOTHING""",
                     """UPDATE system.schema_release SET "Starts" = '{}'""", "DELETE FROM system.schema_release"
                 })
        {
            await using var command = new NpgsqlCommand(write, runtime);
            var denied = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(cancellationToken));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }

        await using var deployment = new NpgsqlConnection(database.ConnectionString);
        await deployment.OpenAsync(cancellationToken);
        var other = new PlatformRelease("99.0.0", [PlatformRelease.Current.Release]);
        await SchemaMigration.WriteReleaseAsync(deployment, other, cancellationToken);
        var recorded = await SchemaMigration.ReadReleaseAsync(runtime, cancellationToken);
        Assert.Equal("99.0.0", recorded?.Release);
        Assert.Equal(other.Starts, recorded?.Starts);
    }

    [Theory]
    [InlineData(GrantSet.Authentication)]
    [InlineData(GrantSet.Authentication, GrantSet.OAuthIssuer)]
    [InlineData(GrantSet.OAuthValidation)]
    [InlineData(GrantSet.Webhooks)]
    public async Task Narrower_grant_sets_read_the_recorded_release_and_pass_the_startup_check(params GrantSet[] sets)
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        var login = await database.CreateConnectionAsync(sets);
        await SchemaMigration.AssertCompatibleAsync(new(login), cancellationToken);
        await using var connection = new NpgsqlConnection(login);
        await connection.OpenAsync(cancellationToken);
        Assert.Equal(PlatformRelease.Current.Starts, (await SchemaMigration.ReadReleaseAsync(connection, cancellationToken))?.Starts);
    }

    private static string Role(string connection) => new NpgsqlConnectionStringBuilder(connection).Username!;

    private static async Task ExecuteAsync(PostgresDatabase database, string sql, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<List<string>> PrivilegesAsync(PostgresDatabase database, string role, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            SELECT 'table ' || c.oid::regclass || ' ' || a.privilege_type
                FROM pg_class c, aclexplode(c.relacl) a WHERE a.grantee = $1::regrole
            UNION ALL SELECT 'column ' || c.oid::regclass || '.' || quote_ident(t.attname) || ' ' || a.privilege_type
                FROM pg_attribute t JOIN pg_class c ON c.oid = t.attrelid, aclexplode(t.attacl) a WHERE a.grantee = $1::regrole
            UNION ALL SELECT 'schema ' || n.nspname || ' ' || a.privilege_type
                FROM pg_namespace n, aclexplode(n.nspacl) a WHERE a.grantee = $1::regrole
            ORDER BY 1
            """, connection) { Parameters = { new() { Value = role } } };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var privileges = new List<string>();
        while (await reader.ReadAsync(cancellationToken)) privileges.Add(reader.GetString(0));
        return privileges;
    }
}
