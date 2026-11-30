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
