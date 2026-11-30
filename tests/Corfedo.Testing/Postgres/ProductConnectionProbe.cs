using System.Collections.Concurrent;
using System.Data.Common;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Corfedo.Testing.Postgres;

/// <summary>Observes only connections tagged for one test operation, excluding Corfedo Work and fixture queries.</summary>
public sealed class ProductConnectionProbe
{
    private readonly string _observerConnection;
    private readonly string _applicationName = "operation-" + Guid.NewGuid().ToString("N");
    private readonly Func<bool>? _requestActive;
    public string ConnectionString { get; }
    public DbConnectionInterceptor Closure { get; }
    public ProductConnectionProbe(string runtimeConnection, string observerConnection, Func<bool>? requestActive = null)
    {
        _observerConnection = observerConnection;
        _requestActive = requestActive;
        // Physical session counts prove release during external work; idle pooled sessions would obscure that assertion.
        ConnectionString = new NpgsqlConnectionStringBuilder(runtimeConnection) { ApplicationName = _applicationName, Pooling = false }.ConnectionString;
        Closure = new SessionClosure(this);
    }
    public async Task<int> OpenConnectionsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_observerConnection);
        await connection.OpenAsync(cancellationToken);
        await using var query = connection.CreateCommand();
        query.CommandText = "SELECT count(*)::int FROM pg_stat_activity WHERE datname = current_database() AND application_name = @name";
        query.Parameters.AddWithValue("name", _applicationName);
        return (int)(await query.ExecuteScalarAsync(cancellationToken))!;
    }

    // PostgreSQL removes a backend asynchronously after the client closes its socket.
    // Await removal at EF's completed-close boundary so provider observations count owned sessions.
    private sealed class SessionClosure(ProductConnectionProbe probe) : DbConnectionInterceptor
    {
        private readonly ConcurrentDictionary<Guid, (int Pid, string Application)> _sessions = [];

        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
        {
            // With a request predicate, the product context's sessions open on the probe's connection rather than the configured one; Gateway refreshes
            // share the request options, so their sessions are retained under a distinct tag.
            if (probe._requestActive is { } active)
                connection.ConnectionString = new NpgsqlConnectionStringBuilder(probe.ConnectionString)
                { ApplicationName = active() ? probe._applicationName : "refresh-" + probe._applicationName }.ConnectionString;
            return result;
        }

        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(ConnectionOpening(connection, eventData, result));

        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) =>
            _sessions[eventData.ConnectionId] = (((NpgsqlConnection)connection).ProcessID,
                new NpgsqlConnectionStringBuilder(connection.ConnectionString).ApplicationName!);

        public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            ConnectionOpened(connection, eventData);
            return Task.CompletedTask;
        }

        public override Task ConnectionClosedAsync(DbConnection connection, ConnectionEndEventData eventData) =>
            AwaitClosedAsync(eventData.ConnectionId);

        public override Task ConnectionDisposedAsync(DbConnection connection, ConnectionEndEventData eventData) =>
            AwaitClosedAsync(eventData.ConnectionId);

        private async Task AwaitClosedAsync(Guid connectionId)
        {
            if (!_sessions.TryRemove(connectionId, out var session)) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var observer = new NpgsqlConnection(probe._observerConnection);
            await observer.OpenAsync(timeout.Token);
            await using var query = observer.CreateCommand();
            query.CommandText = "SELECT NOT EXISTS (SELECT FROM pg_stat_activity WHERE datname = current_database() AND application_name = @name AND pid = @pid)";
            query.Parameters.AddWithValue("name", session.Application);
            query.Parameters.AddWithValue("pid", session.Pid);
            await Eventual.UntilAsync(async () => (bool)(await query.ExecuteScalarAsync(timeout.Token))!,
                "closed operation PostgreSQL backend removal", TimeSpan.FromSeconds(5));
        }
    }
}
