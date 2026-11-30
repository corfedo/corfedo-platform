using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Changes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Corfedo.Testing.Postgres;

/// <summary>One production change-feed listener with its own Corfedo Work signals, as one Gateway replica runs it, against an isolated test database.</summary>
public sealed class ChangeFeedReplica : IAsyncDisposable
{
    private readonly PostgresSignals _signals;
    private readonly ChangeFeedListener _listener;
    public ChangeFeedClock Clock { get; }
    public ChangeFeedOptions Options { get; }

    private ChangeFeedReplica(string connection, ChangeFeedOptions options, Func<ChangeFeedClock, IEnumerable<IChangeFeedSubscriber>> subscribers)
    {
        Options = options; Clock = new(options, TimeProvider.System);
        _signals = new(connection);
        _listener = new(new(connection), options, Clock, _signals.Signals, subscribers(Clock), TimeProvider.System, NullLogger<ChangeFeedListener>.Instance);
    }

    public static async Task<ChangeFeedReplica> StartAsync(string connection, params IChangeFeedSubscriber[] subscribers) =>
        await StartAsync(connection, new ChangeFeedOptions { PollInterval = TimeSpan.FromMilliseconds(50) }, subscribers);

    public static async Task<ChangeFeedReplica> StartAsync(string connection, ChangeFeedOptions options, params IChangeFeedSubscriber[] subscribers)
    {
        return await StartAsync(connection, options, _ => subscribers);
    }

    public static async Task<ChangeFeedReplica> StartAsync(string connection, ChangeFeedOptions options,
        Func<ChangeFeedClock, IEnumerable<IChangeFeedSubscriber>> subscribers)
    {
        var replica = new ChangeFeedReplica(connection, options, subscribers);
        await replica._listener.StartAsync(CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!replica.Clock.IsReady) await Task.Delay(20, timeout.Token);
        return replica;
    }

    public async ValueTask DisposeAsync()
    {
        await _listener.StopAsync(CancellationToken.None);
        _listener.Dispose();
        await _signals.DisposeAsync();
    }

    public static async Task<int> CountAsync(string connection, ChangeKind kind, string? key = null)
    {
        await using var db = new NpgsqlConnection(connection);
        await db.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT count(*)::int FROM system.change_feed WHERE \"Kind\" = $1 AND ($2::text IS NULL OR \"Key\" = $2)", db)
        { Parameters = { new() { Value = (short)kind }, new() { Value = (object?)key ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Text } } };
        return (int)(await command.ExecuteScalarAsync())!;
    }
}

/// <summary>Records every applied row of every kind for assertions; it performs no state derivation of its own.</summary>
public sealed class RecordingSubscriber : IChangeFeedSubscriber
{
    private readonly Lock _gate = new();
    private readonly List<ChangeFeedRow> _rows = [];
    public int Reloads;
    public IReadOnlySet<ChangeKind> Kinds { get; } = Enum.GetValues<ChangeKind>().ToHashSet();
    public IReadOnlyList<ChangeFeedRow> Rows { get { lock (_gate) return _rows.ToArray(); } }
    public Task ReloadAsync(CancellationToken cancellationToken) { Interlocked.Increment(ref Reloads); return Task.CompletedTask; }
    public void Apply(ChangeFeedTick tick) { lock (_gate) _rows.AddRange(tick.Rows); }
}
