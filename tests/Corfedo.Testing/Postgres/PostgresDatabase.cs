using Corfedo.Runtime.Persistence;
using Npgsql;
using System.Security.Cryptography;

namespace Corfedo.Testing.Postgres;

/// <summary>Owns an isolated disposable database on the configured PostgreSQL test server.</summary>
public sealed class PostgresDatabase : IAsyncDisposable
{
    private readonly PostgresTestServer _server;
    private readonly List<string> _roles = [];
    private readonly List<string> _connections = [];
    private bool _disposed;
    public string Name { get; } = "corfedo_test_" + Guid.NewGuid().ToString("N");
    public string ConnectionString { get; }

    /// <summary>
    /// The disk storage root of the processes over this database, so that each process's storage target is the one the database's storage
    /// claim names (<see cref="StorageRootOf"/>). It is deleted with the database.
    /// </summary>
    public string StorageRoot => StorageRootOf(ConnectionString);

    /// <summary>
    /// The disk storage root of the processes over the database that <paramref name="connection"/> names: one directory per database under the
    /// temporary directory, which nothing creates before a fixture writes to it.
    /// </summary>
    public static string StorageRootOf(string connection) =>
        Path.Combine(Path.GetTempPath(), "corfedo-storage-" + new NpgsqlConnectionStringBuilder(connection).Database);
    private PostgresDatabase(PostgresTestServer server)
    {
        _server = server;
        ConnectionString = new NpgsqlConnectionStringBuilder(server.ConnectionString)
        // Hosts size their pools from the connection budget, which refuses a pool size in the connection string.
        { Database = Name, Pooling = true, MinPoolSize = 0, ConnectionIdleLifetime = 1, ConnectionPruningInterval = 1 }.ConnectionString;
        _connections.Add(ConnectionString);
    }
    public static Task<PostgresDatabase> CreateAsync() => CreateAsync(empty: false);
    /// <summary>Installation and upgrade tests exercise migrations against a real empty database.</summary>
    public static Task<PostgresDatabase> CreateEmptyAsync() => CreateAsync(empty: true);
    private static async Task<PostgresDatabase> CreateAsync(bool empty)
    {
        var server = await PostgresTestServer.GetAsync();
        var database = new PostgresDatabase(server);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await using var command = server.Admin.CreateCommand($"CREATE DATABASE {database.Name} TEMPLATE {(empty ? "template0" : server.Template)} STRATEGY WAL_LOG");
            await command.ExecuteNonQueryAsync(timeout.Token);
            return database;
        }
        catch { await database.DisposeAsync(); throw; }
    }
    public Task<string> CreateRuntimeConnectionAsync() => CreateConnectionAsync(GrantSet.Runtime);
    public Task<string> CreateAuthenticationConnectionAsync() => CreateConnectionAsync(GrantSet.Authentication);
    public Task<string> CreateOAuthValidationConnectionAsync() => CreateConnectionAsync(GrantSet.OAuthValidation);
    /// <summary>Issuer credential: authentication grants plus OAuth lifecycle writes.</summary>
    public Task<string> CreateOAuthIssuerConnectionAsync() => CreateConnectionAsync(GrantSet.Authentication, GrantSet.OAuthIssuer);
    /// <summary>A non-owner login holding exactly the named grant sets, as <c>migrate</c> applies them.</summary>
    public async Task<string> CreateConnectionAsync(params GrantSet[] grantSets)
    {
        var role = "corfedo_runtime_" + Guid.NewGuid().ToString("N");
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await using var admin = new NpgsqlConnection(ConnectionString);
        await admin.OpenAsync();
        await using var create = admin.CreateCommand();
        // Identifiers and the hex credential are generated locally, never request input.
        create.CommandText = $"CREATE ROLE {role} LOGIN PASSWORD '{password}'; GRANT CONNECT ON DATABASE {Name} TO {role};";
        await create.ExecuteNonQueryAsync();
        _roles.Add(role);
        await DatabaseGrants.ApplyAsync(new(ConnectionString), grantSets.Select(set => (set, role)), CancellationToken.None);
        var connection = new NpgsqlConnectionStringBuilder(ConnectionString) { Username = role, Password = password }.ConnectionString;
        _connections.Add(connection);
        return connection;
    }
    public async Task RevokeSessionReadsAsync(string runtimeConnection)
    {
        var settings = new NpgsqlConnectionStringBuilder(runtimeConnection);
        if (settings.Database != Name || settings.Username is not { } role || !_roles.Contains(role))
            throw new ArgumentException("Fault injection requires this fixture's runtime credential.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var admin = new NpgsqlConnection(ConnectionString);
        await admin.OpenAsync(timeout.Token);
        await using var command = admin.CreateCommand();
        command.CommandText = $"REVOKE SELECT ON identity.sessions FROM {role}";
        await command.ExecuteNonQueryAsync(timeout.Token);
    }
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        // Fixture hosts must stop first. Clear only pools owned by this database, never other tests' pools.
        foreach (var connectionString in _connections)
        {
            using var connection = new NpgsqlConnection(connectionString);
            NpgsqlConnection.ClearPool(connection);
        }
        await using var command = _server.Admin.CreateCommand($"DROP DATABASE IF EXISTS {Name} WITH (FORCE)");
        await command.ExecuteNonQueryAsync(timeout.Token);
        foreach (var role in _roles)
        {
            await using var drop = _server.Admin.CreateCommand($"DROP ROLE {role}");
            await drop.ExecuteNonQueryAsync(timeout.Token);
        }
        if (Directory.Exists(StorageRoot)) Directory.Delete(StorageRoot, recursive: true);
    }
}
