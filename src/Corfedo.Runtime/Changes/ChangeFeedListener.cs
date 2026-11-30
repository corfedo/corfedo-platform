using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Persistence;
using Corfedo.Work;

namespace Corfedo.Runtime.Changes;

/// <summary>
/// Follows system.change_feed on one dedicated connection, so its reads never wait for the product pool. A Corfedo Work signal on
/// <see cref="ChangeFeedSignals.Topic"/>, a resync of the signals after their listener (re)connects, or the poll timer starts a tick; each tick
/// reads visible committed rows from the previous snapshot xmin and database time, and applies each subscriber the rows of the kinds it declared.
/// </summary>
public sealed class ChangeFeedListener(DatabaseLogin login, ChangeFeedOptions options, ChangeFeedClock clock, IWorkSignals signals,
    IEnumerable<IChangeFeedSubscriber> subscribers, TimeProvider time, ILogger<ChangeFeedListener> logger) : BackgroundService, ISignalSubscriber
{
    /// <summary>The name of the listener's own unpooled connection, one per process.</summary>
    public const string ApplicationName = "corfedo-change-feed";

    private readonly IChangeFeedSubscriber[] _subscribers = subscribers.ToArray();
    private ulong? _after;
    private DateTimeOffset _lastRead;
    // Completed by a signal; a signal during a tick makes the next wait end at once.
    private TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Dictionary<long, ulong> _applied = [];

    void ISignalSubscriber.Received(string key) => Volatile.Read(ref _signal).TrySetResult();

    void ISignalSubscriber.Resync() => Volatile.Read(ref _signal).TrySetResult();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        options.Validate();
        using var subscription = signals.Subscribe(ChangeFeedSignals.Topic, this);
        await using var dataSource = DatabasePools.Unpooled(login, configured =>
            new NpgsqlConnectionStringBuilder(configured) { KeepAlive = 10, ApplicationName = ApplicationName }.ConnectionString);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var connection = await dataSource.OpenConnectionAsync(stoppingToken);
                while (!stoppingToken.IsCancellationRequested)
                {
                    // Reset before reading, so a signal of a commit the tick may miss ends the next wait.
                    if (Volatile.Read(ref _signal).Task.IsCompleted)
                        Volatile.Write(ref _signal, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                    if (_after is null) await ReloadAsync(connection, stoppingToken);
                    await TickAsync(connection, stoppingToken);
                    try { await Volatile.Read(ref _signal).Task.WaitAsync(options.PollInterval, time, stoppingToken); }
                    catch (TimeoutException) { }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                // The lower bound survives reconnection: the next successful tick catches up every finished transaction.
                // A password file failure names its file and setting and no secret, so the warning carries it.
                if (DatabasePasswordFileException.CauseOf(error) is { } passwordFile) logger.PasswordFileFailed(passwordFile.Message);
                else logger.ReadFailed(error.GetType().Name);
                try { await Task.Delay(options.PollInterval, time, stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task ReloadAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        // Capture the bound before loading: every transaction unfinished now has an xid at or above it and is replayed afterwards.
        await using var command = new NpgsqlCommand("SELECT pg_snapshot_xmin(pg_current_snapshot()), now()", connection);
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            await reader.ReadAsync(ct);
            _after = reader.GetFieldValue<ulong>(0);
            _lastRead = reader.GetFieldValue<DateTimeOffset>(1);
            _applied.Clear();
        }
        try { foreach (var subscriber in _subscribers) await subscriber.ReloadAsync(ct); }
        catch { _after = null; throw; }
    }

    private async Task TickAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        var started = time.GetTimestamp();
        await using var batch = new NpgsqlBatch(connection)
        {
            BatchCommands =
            {
                new("""
                    SELECT s.xmin, now(), f."Kind", f."TenantId", f."Key", f."Revision", f."Id", f."TransactionId",
                        (SELECT coalesce(extract(epoch FROM now() - min(xact_start)), 0)::double precision
                         FROM pg_stat_activity WHERE pid <> pg_backend_pid())
                    FROM (SELECT pg_snapshot_xmin(pg_current_snapshot()) AS xmin) s
                    LEFT JOIN LATERAL (SELECT c."Kind", c."TenantId", c."Key", c."Revision", c."TransactionId", c."Id" FROM system.change_feed c
                        WHERE c."TransactionId" >= $1) f ON true
                    ORDER BY f."TransactionId", f."Id"
                    """) { Parameters = { new() { Value = _after!.Value, NpgsqlDbType = NpgsqlDbType.Xid8 } } }
            }
        };
        var rows = new List<ChangeFeedRow>();
        var overlap = new Dictionary<long, ulong>();
        var overlapOverflow = false;
        ulong xmin = 0;
        DateTimeOffset now = default;
        double transactionLagSeconds = 0;
        await using (var reader = await batch.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                xmin = reader.GetFieldValue<ulong>(0);
                now = reader.GetFieldValue<DateTimeOffset>(1);
                transactionLagSeconds = reader.GetDouble(8);
                if (reader.IsDBNull(2)) continue;
                var id = reader.GetInt64(6);
                var transactionId = reader.GetFieldValue<ulong>(7);
                if (!overlapOverflow && transactionId >= xmin)
                {
                    overlap.Add(id, transactionId);
                    if (overlap.Count > options.MaximumRows)
                    {
                        overlapOverflow = true;
                        overlap.Clear();
                    }
                }
                if (_applied.ContainsKey(id)) continue;
                rows.Add(new() { Kind = (ChangeKind)reader.GetInt16(2), TenantId = reader.IsDBNull(3) ? null : reader.GetGuid(3),
                    Key = reader.IsDBNull(4) ? null : reader.GetString(4), Revision = reader.GetInt64(5) });
            }
        }
        // Retention may already have deleted unread rows once half its interval has passed since the last read.
        // That gap rebuilds derived state from current rows instead of trusting the window.
        if (now - _lastRead > options.Retention / 2)
        {
            logger.WindowReloaded();
            _after = null;
            await ReloadAsync(connection, ct);
            return;
        }
        // An oversized overlap disables deduplication for the next tick, never application or freshness.
        if (overlapOverflow)
            logger.OverlapExceeded(options.MaximumRows, transactionLagSeconds);
        foreach (var subscriber in _subscribers)
        {
            var kinds = subscriber.Kinds;
            var applied = rows.Where(row => kinds.Contains(row.Kind)).ToArray();
            if (applied.Length != 0) subscriber.Apply(new() { DatabaseNow = now, Rows = applied });
        }
        _after = xmin;
        _lastRead = now;
        _applied = overlap;
        clock.Succeeded(now, started);
    }
}

internal static partial class ChangeFeedListenerLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Change feed read failed ({FailureType}); reconnecting.")]
    internal static partial void ReadFailed(this ILogger logger, string failureType);
    [LoggerMessage(Level = LogLevel.Warning, Message = "Change feed cannot connect and retries. {Reason}")]
    internal static partial void PasswordFileFailed(this ILogger logger, string reason);
    [LoggerMessage(Level = LogLevel.Warning, Message = "Change feed window cannot be applied incrementally; reloading derived state.")]
    internal static partial void WindowReloaded(this ILogger logger);
    [LoggerMessage(Level = LogLevel.Warning, Message = "Change feed overlap exceeds {MaximumRows} rows; applying without deduplication. Oldest open transaction age: {TransactionLagSeconds} seconds.")]
    internal static partial void OverlapExceeded(this ILogger logger, int maximumRows, double transactionLagSeconds);
}
