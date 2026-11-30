using System.Data.Common;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Corfedo.Data.DesignTime;

/// <summary>
/// Unprepares a connection's statements before it returns to the pool when one of its commands failed or was cancelled.
/// Npgsql 10.0.3 marks an auto-prepared statement prepared once PostgreSQL parses it; when the preparing execution then
/// fails or is cancelled during Bind, the statement never gets its row description and its next execution on that
/// pooled connection fails with "Received unexpected backend message DataRow" (npgsql/npgsql#6391). Remove when the
/// pinned Npgsql release prepares statements only after they are described.
/// </summary>
internal sealed class PreparedStatementRecovery : IDbCommandInterceptor, IDbConnectionInterceptor
{
    public static PreparedStatementRecovery Instance { get; } = new();

    private static readonly ConditionalWeakTable<DbConnection, object> Failed = [];

    public void CommandFailed(DbCommand command, CommandErrorEventData eventData) => Mark(eventData.Connection);

    public Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Mark(eventData.Connection);
        return Task.CompletedTask;
    }

    public void CommandCanceled(DbCommand command, CommandEndEventData eventData) => Mark(eventData.Connection);

    public Task CommandCanceledAsync(DbCommand command, CommandEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Mark(eventData.Connection);
        return Task.CompletedTask;
    }

    public InterceptionResult ConnectionClosing(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
    {
        Recover(connection);
        return result;
    }

    public ValueTask<InterceptionResult> ConnectionClosingAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
    {
        Recover(connection);
        return ValueTask.FromResult(result);
    }

    private static void Mark(DbConnection? connection)
    {
        if (connection is not null) Failed.AddOrUpdate(connection, Instance);
    }

    // A connection that is no longer open is broken and is not returned to the pool.
    private static void Recover(DbConnection connection)
    {
        if (Failed.Remove(connection) && connection is NpgsqlConnection { State: System.Data.ConnectionState.Open } npgsql) npgsql.UnprepareAll();
    }
}
