using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Corfedo.Testing.Postgres;

/// <summary>Counts application SQL and transaction boundaries separately, without retaining parameters or credentials.</summary>
public sealed class DatabaseCommandCapture : DbCommandInterceptor, IDbTransactionInterceptor
{
    private static readonly AsyncLocal<RequestScope?> CurrentRequest = new();
    // The ambient HTTP request of a host that registers the context accessor, as the composed profile hosts do.
    private static readonly Microsoft.AspNetCore.Http.HttpContextAccessor Ambient = new();
    private readonly AsyncLocal<bool> _localRequest = new();
    private bool _requestsOnly;
    private bool _measuring;
    public ConcurrentQueue<string> Commands { get; } = new();
    // Context identity separates an operation's SQL from a concurrently consumed local event without hiding either command stream.
    public ConcurrentQueue<(Guid ContextId, string Sql)> ContextCommands { get; } = new();
    public ConcurrentQueue<Guid> TransactionContexts { get; } = new();
    public ConcurrentQueue<(Guid ContextId, string Sql)> BackgroundCommands { get; } = new();
    public ConcurrentQueue<Guid> BackgroundTransactionContexts { get; } = new();
    private int _starts, _commits, _rollbacks;
    private int _backgroundStarts, _backgroundCommits, _backgroundRollbacks;
    public int TransactionStarts => Volatile.Read(ref _starts);
    public int TransactionCommits => Volatile.Read(ref _commits);
    public int TransactionRollbacks => Volatile.Read(ref _rollbacks);
    public int BackgroundTransactionStarts => Volatile.Read(ref _backgroundStarts);
    public int BackgroundTransactionCommits => Volatile.Read(ref _backgroundCommits);
    public int BackgroundTransactionRollbacks => Volatile.Read(ref _backgroundRollbacks);
    // Gateway fixtures retain refresh work separately from SQL owned by the measured request.
    public void ScopeToRequests() => _requestsOnly = true;
    public static IDisposable BeginRequest() => new RequestScope();
    public static bool RequestActive => CurrentRequest.Value?.Active == true || Ambient.HttpContext is not null;
    private bool InRequest => !_requestsOnly || !Volatile.Read(ref _measuring) || _localRequest.Value || RequestActive;
    private sealed class RequestScope : IDisposable
    {
        private readonly RequestScope? _previous = CurrentRequest.Value;
        private int _active = 1;
        public bool Active => Volatile.Read(ref _active) != 0;
        public RequestScope() => CurrentRequest.Value = this;
        public void Dispose()
        {
            Interlocked.Exchange(ref _active, 0);
            CurrentRequest.Value = _previous;
        }
    }
    public void Reset()
    {
        // The initiating flow covers local calls; HTTPS fixtures bind the server's independent flow.
        _localRequest.Value = true;
        Volatile.Write(ref _measuring, true);
        Commands.Clear(); ContextCommands.Clear(); TransactionContexts.Clear();
        BackgroundCommands.Clear(); BackgroundTransactionContexts.Clear();
        Interlocked.Exchange(ref _starts, 0); Interlocked.Exchange(ref _commits, 0); Interlocked.Exchange(ref _rollbacks, 0);
        Interlocked.Exchange(ref _backgroundStarts, 0); Interlocked.Exchange(ref _backgroundCommits, 0); Interlocked.Exchange(ref _backgroundRollbacks, 0);
    }
    private void Capture(DbCommand command, CommandEventData data)
    {
        var context = data.Context?.ContextId.InstanceId ?? Guid.Empty;
        if (InRequest) { Commands.Enqueue(command.CommandText); ContextCommands.Enqueue((context, command.CommandText)); }
        else BackgroundCommands.Enqueue((context, command.CommandText));
    }
    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData data, InterceptionResult<DbDataReader> result)
    { Capture(command, data); return result; }
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData data, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    { Capture(command, data); return ValueTask.FromResult(result); }
    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData data, InterceptionResult<int> result)
    { Capture(command, data); return result; }
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData data, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    { Capture(command, data); return ValueTask.FromResult(result); }
    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData data, InterceptionResult<object> result)
    { Capture(command, data); return result; }
    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData data, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    { Capture(command, data); return ValueTask.FromResult(result); }
    public InterceptionResult<DbTransaction> TransactionStarting(DbConnection connection, TransactionStartingEventData data, InterceptionResult<DbTransaction> result)
    { Start(data); return result; }
    public ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection, TransactionStartingEventData data, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
    { Start(data); return ValueTask.FromResult(result); }
    private void Start(TransactionStartingEventData data)
    {
        if (InRequest) { TransactionContexts.Enqueue(data.Context?.ContextId.InstanceId ?? Guid.Empty); Interlocked.Increment(ref _starts); }
        else { BackgroundTransactionContexts.Enqueue(data.Context?.ContextId.InstanceId ?? Guid.Empty); Interlocked.Increment(ref _backgroundStarts); }
    }
    public void TransactionCommitted(DbTransaction transaction, TransactionEndEventData data)
    { if (InRequest) Interlocked.Increment(ref _commits); else Interlocked.Increment(ref _backgroundCommits); }
    public Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData data, CancellationToken cancellationToken = default)
    { TransactionCommitted(transaction, data); return Task.CompletedTask; }
    public void TransactionRolledBack(DbTransaction transaction, TransactionEndEventData data)
    { if (InRequest) Interlocked.Increment(ref _rollbacks); else Interlocked.Increment(ref _backgroundRollbacks); }
    public Task TransactionRolledBackAsync(DbTransaction transaction, TransactionEndEventData data, CancellationToken cancellationToken = default)
    { TransactionRolledBack(transaction, data); return Task.CompletedTask; }
}
