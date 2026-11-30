using System.Security.Cryptography;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Hosting;
using Corfedo.Runtime.Persistence;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Corfedo.Runtime.Tests.Persistence;

/// <summary>Logins whose password comes from a file, against PostgreSQL password authentication.</summary>
[Trait("Category", "Integration")]
public sealed class DatabasePasswordFileTests : IDisposable
{
    private readonly string _directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "corfedo-passwords-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_directory, true);

    [Fact]
    public async Task Every_pool_connects_with_the_password_in_its_file()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        var runtime = Login("Corfedo", await database.CreateRuntimeConnectionAsync(), "\n");
        var authentication = Login("Authentication", await database.CreateAuthenticationConnectionAsync(), "\r\n");
        await using var pools = new DatabasePools(new() { Corfedo = runtime, Authentication = authentication }, new(),
            [new(DatabasePools.WorkName, 4), new(DatabasePools.WorkListenerName, 1), new(DatabasePools.AuthenticationName, DatabasePools.AuthenticationConnections)]);

        foreach (var (pool, login) in new[] { (pools.Product, runtime), (pools.Work, runtime), (pools.WorkListener, runtime), (pools.Authentication, authentication) })
        {
            await using var command = pool.CreateCommand("SELECT current_user::text");
            Assert.Equal(new NpgsqlConnectionStringBuilder(login.ConnectionString).Username, await command.ExecuteScalarAsync(cancellationToken));
        }

        // The connection string alone holds no password, and the server requires one.
        await using var withoutFile = DatabasePools.Unpooled(new(runtime.ConnectionString));
        await Assert.ThrowsAnyAsync<NpgsqlException>(() => withoutFile.OpenConnectionAsync(cancellationToken).AsTask());
    }

    [Fact]
    public async Task A_replaced_password_file_reaches_new_physical_connections_and_a_pooled_connection_never_reads_it()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        // Idle connections stay in the pool for the whole test.
        var configured = new NpgsqlConnectionStringBuilder(await database.CreateRuntimeConnectionAsync()) { ConnectionIdleLifetime = 300 };
        var runtime = Login("Corfedo", configured.ConnectionString, "\n");
        await using var pools = new DatabasePools(new() { Corfedo = runtime }, new(), []);
        int first;
        await using (var connection = await pools.Product.OpenConnectionAsync(cancellationToken)) first = connection.ProcessID;

        var rotated = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await using (var admin = NpgsqlDataSource.Create(database.ConnectionString))
        await using (var alter = admin.CreateCommand($"ALTER ROLE {configured.Username} PASSWORD '{rotated}'"))
            await alter.ExecuteNonQueryAsync(cancellationToken);

        // The pooled connection is reused without authentication. A second, physical connection reads the file, which still holds the
        // previous password.
        await using var pooled = await pools.Product.OpenConnectionAsync(cancellationToken);
        Assert.Equal(first, pooled.ProcessID);
        var stale = await Assert.ThrowsAsync<PostgresException>(() => pools.Product.OpenConnectionAsync(cancellationToken).AsTask());
        Assert.Equal(PostgresErrorCodes.InvalidPassword, stale.SqlState);

        await File.WriteAllTextAsync(runtime.PasswordFile!, rotated, cancellationToken);
        await using var physical = await pools.Product.OpenConnectionAsync(cancellationToken);
        Assert.NotEqual(first, physical.ProcessID);

        // Without the file, the idle connection is still handed out, and only a physical connection fails.
        File.Delete(runtime.PasswordFile!);
        await pooled.CloseAsync();
        await using var reused = await pools.Product.OpenConnectionAsync(cancellationToken);
        Assert.Equal(first, reused.ProcessID);
        var missing = await Assert.ThrowsAsync<NpgsqlException>(() => pools.Product.OpenConnectionAsync(cancellationToken).AsTask());
        AssertNamesFile(runtime, missing, "cannot be read", rotated);
    }

    [Fact]
    public async Task A_missing_or_empty_password_file_fails_the_connection_and_names_the_file_and_its_setting()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        var connection = new NpgsqlConnectionStringBuilder(await database.CreateRuntimeConnectionAsync());
        var password = connection.Password!;
        var runtime = Login("Corfedo", connection.ConnectionString, "");

        await File.WriteAllTextAsync(runtime.PasswordFile!, "\n", cancellationToken);
        var empty = await Assert.ThrowsAsync<NpgsqlException>(() => SchemaMigration.AssertCompatibleAsync(runtime, cancellationToken));
        AssertNamesFile(runtime, empty, "is empty", password);

        File.Delete(runtime.PasswordFile!);
        await using var dataSource = DatabasePools.Unpooled(runtime);
        var missing = await Assert.ThrowsAsync<NpgsqlException>(() => dataSource.OpenConnectionAsync(cancellationToken).AsTask());
        AssertNamesFile(runtime, missing, "cannot be read", password);
        // The synchronous open reads the file the same way.
        AssertNamesFile(runtime, Assert.Throws<NpgsqlException>(() => dataSource.OpenConnection()), "cannot be read", password);
    }

    [Fact]
    public async Task Migration_grants_the_startup_checks_and_the_change_feed_listener_use_the_password_file()
    {
        await using var database = await PostgresDatabase.CreateEmptyAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        var deployment = Login("Migration", database.ConnectionString, "\n");
        await SchemaMigration.ApplyAsync(deployment, cancellationToken);
        await SchemaMigration.RequireDeploymentCredentialAsync(deployment, "Migrate", cancellationToken);

        var connection = await database.CreateConnectionAsync();
        await DatabaseGrants.ApplyAsync(deployment, [(GrantSet.Runtime, new NpgsqlConnectionStringBuilder(connection).Username!)], cancellationToken);
        var runtime = Login("Corfedo", connection, "\n");
        await SchemaMigration.AssertCompatibleAsync(runtime, cancellationToken);
        await WorkspaceHosts.AssertConsistentAsync(runtime,
            new() { Mode = HostingMode.SingleTenant, PublicOrigin = new("https://code.example.com/") }, cancellationToken);

        var options = new ChangeFeedOptions { PollInterval = TimeSpan.FromMilliseconds(50) };
        var clock = new ChangeFeedClock(options, TimeProvider.System);
        await using var signals = new PostgresSignals(database.ConnectionString);
        using var listener = new ChangeFeedListener(runtime, options, clock, signals.Signals, [], TimeProvider.System, NullLogger<ChangeFeedListener>.Instance);
        await listener.StartAsync(cancellationToken);
        try { await Eventual.UntilAsync(() => Task.FromResult(clock.IsReady), "the change feed listener's first read"); }
        finally { await listener.StopAsync(CancellationToken.None); }
    }

    [Fact]
    public async Task The_change_feed_listener_names_the_password_file_and_its_setting_while_it_cannot_connect_and_recovers_with_the_file()
    {
        await using var database = await PostgresDatabase.CreateAsync();
        var cancellationToken = TestContext.Current.CancellationToken;
        var connection = new NpgsqlConnectionStringBuilder(await database.CreateRuntimeConnectionAsync());
        var password = connection.Password!;
        var runtime = Login("Corfedo", connection.ConnectionString, "");
        File.Delete(runtime.PasswordFile!);
        var warnings = new Warnings();
        Task Warned(string reason) => Eventual.UntilAsync(() => Task.FromResult(warnings.Messages.Any(message =>
            message.Contains(runtime.PasswordFile!, StringComparison.Ordinal) && message.Contains("Database:PasswordFiles:Corfedo", StringComparison.Ordinal)
            && message.Contains(reason, StringComparison.Ordinal))), $"a warning that the password file {reason}");

        var options = new ChangeFeedOptions { PollInterval = TimeSpan.FromMilliseconds(50) };
        var clock = new ChangeFeedClock(options, TimeProvider.System);
        await using var signals = new PostgresSignals(database.ConnectionString);
        using var listener = new ChangeFeedListener(runtime, options, clock, signals.Signals, [], TimeProvider.System, warnings);
        await listener.StartAsync(cancellationToken);
        try
        {
            await Warned("cannot be read");
            await File.WriteAllTextAsync(runtime.PasswordFile!, "\n", cancellationToken);
            await Warned("is empty");
            Assert.False(clock.IsReady);
            await File.WriteAllTextAsync(runtime.PasswordFile!, password, cancellationToken);
            await Eventual.UntilAsync(() => Task.FromResult(clock.IsReady), "the change feed listener's first read");
        }
        finally { await listener.StopAsync(CancellationToken.None); }
        Assert.DoesNotContain(warnings.Messages, message => message.Contains(password, StringComparison.Ordinal));
    }

    /// <summary>The login of <paramref name="connectionString"/> with its password moved to a file that ends with <paramref name="ending"/>.</summary>
    private DatabaseLogin Login(string name, string connectionString, string ending)
    {
        var settings = new NpgsqlConnectionStringBuilder(connectionString);
        var file = Path.Combine(_directory, Guid.NewGuid().ToString("N"));
        File.WriteAllText(file, settings.Password + ending);
        settings.Password = null;
        return new(name, settings.ConnectionString, file);
    }

    private static void AssertNamesFile(DatabaseLogin login, NpgsqlException failure, string reason, string password)
    {
        var cause = Assert.IsType<DatabasePasswordFileException>(failure.InnerException);
        Assert.Contains(login.PasswordFile!, cause.Message, StringComparison.Ordinal);
        Assert.Contains("Database:PasswordFiles:Corfedo", cause.Message, StringComparison.Ordinal);
        Assert.Contains(reason, cause.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(password, failure.ToString(), StringComparison.Ordinal);
    }

    private sealed class Warnings : ILogger<ChangeFeedListener>
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _messages = new();
        public IReadOnlyCollection<string> Messages => _messages;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) _messages.Enqueue(formatter(state, exception));
        }
    }
}
