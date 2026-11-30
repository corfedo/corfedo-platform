using System.Collections.Concurrent;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Changes;
using Microsoft.Extensions.Logging;

namespace Corfedo.Runtime.Snapshots;

/// <summary>
/// Keyed in-memory values of PostgreSQL authority, kept current by the change feed.
/// <list type="bullet">
/// <item>A hit (a value built after every change applied to its key) takes no lock and allocates nothing.</item>
/// <item>Every load records the key's change count before it reads; a value never replaces a newer one, and a change during
/// the load serves the value only to requests that arrived before the change while a rebuild starts at once.</item>
/// <item>The feed delivers rows of the source's kinds only. They reach held values through a tag index; held values are refreshed
/// in the background, and requests arriving after a change wait for the refresh. Rows of observed tags are only kept for the next
/// refresh. A refresh that waits for missing rows retries when rows arrive, and loads in full past the wait deadline.</item>
/// <item>Loads run in arrival order on a bounded number of slots; concurrent requests for one key share one load, which no
/// single request's cancellation ends. Requests fail with <c>resource_exhausted</c> beyond the pending-load bound, and with
/// <c>unavailable</c> past the wait deadline, when a load fails or when the feed is not fresh.</item>
/// <item>Values stay within a byte budget by CLOCK eviction. Not-found results are never retained.</item>
/// <item>A change to every value (<see cref="SnapshotTag.All"/>) drops every entry, as a reload does; the next request loads again.</item>
/// </list>
/// </summary>
public sealed class SnapshotStore<TKey, TValue> : IChangeFeedSubscriber, IDisposable where TKey : notnull where TValue : class
{
    // Fixed retained-memory charges for the entry, its index slots and bookkeeping, added to the source's value size.
    internal const long EntryOverhead = 192;
    internal const long TagOverhead = 96;
    // Rows kept per held value for its next refresh; beyond it the next load is a full load.
    private const int MaximumRetainedRows = 4096;

    private readonly string _name;
    private readonly IReadOnlySet<ChangeKind> _kinds;
    private readonly ISnapshotSource<TKey, TValue> _source;
    private readonly SnapshotStoreOptions _options;
    private readonly ChangeFeedClock _clock;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly SnapshotMetrics _metrics;
    private readonly ITimer _retry;
    private bool _retryArmed;
    private readonly ConcurrentDictionary<TKey, Entry> _entries = new();
    // The writer lock: feed application, load scheduling and completion. Hits never take it.
    private readonly Lock _gate = new();
    private readonly Dictionary<SnapshotTag, HashSet<Entry>> _index = [];
    private readonly Queue<Entry> _queue = new();
    private readonly HashSet<Entry> _running = [];
    private readonly List<Entry> _deferred = [];
    private readonly List<Entry> _ring = [];
    private readonly List<SnapshotTag> _rowTags = [];
    private int _hand;
    private int _queuedFirstLoads;
    private long _bytes;
    private long _epoch;

    /// <param name="name">The source's name, which names the store in metrics and logs.</param>
    /// <param name="kinds">The source's change kinds, which the store subscribes to.</param>
    public SnapshotStore(string name, IReadOnlySet<ChangeKind> kinds, ISnapshotSource<TKey, TValue> source, SnapshotStoreOptions options,
        ChangeFeedClock clock, TimeProvider time, ILogger<SnapshotStore<TKey, TValue>> logger)
    {
        options.Validate();
        // A tuple assignment cannot hold the source: an interface with static abstract members is not a type argument.
        _source = source;
        (_name, _kinds, _options, _clock, _time, _logger) = (name, kinds, options, clock, time, logger);
        _metrics = new(name, () => _queue.Count, () => Volatile.Read(ref _bytes), () => _entries.Count);
        _retry = time.CreateTimer(_ => RetryOnDeadline(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public SnapshotStoreOptions Options => _options;

    public IReadOnlySet<ChangeKind> Kinds => _kinds;

    public ValueTask<TValue?> GetAsync(TKey key, CancellationToken cancellationToken)
    {
        if (_entries.TryGetValue(key, out var entry) && entry.Value is { } held && held.Epoch == Volatile.Read(ref _epoch)
            && held.Built >= Volatile.Read(ref entry.Changes))
        {
            // Written only when clear, so hits on a shared entry do not contend for its cache line.
            if (Volatile.Read(ref entry.Referenced) == 0)
                Volatile.Write(ref entry.Referenced, 1);
            _clock.RequireFresh();
            _metrics.Hit();
            return new(held.Value);
        }

        return WaitAsync(key, cancellationToken);
    }

    private async ValueTask<TValue?> WaitAsync(TKey key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _clock.RequireFresh();
        var deadline = _time.GetTimestamp();
        Entry? arrived = null;
        long required = 0;
        var counted = false;
        while (true)
        {
            Task<Outcome> pending;
            long epoch;
            lock (_gate)
            {
                epoch = _epoch;
                var entry = _entries.GetOrAdd(key, static key => new(key));
                // A replaced entry was created after this request arrived, so any value it holds is current enough.
                if (entry != arrived)
                    (arrived, required) = (entry, Volatile.Read(ref entry.Changes));

                if (entry.Value is { } held && held.Epoch == epoch && held.Built >= required)
                {
                    Volatile.Write(ref entry.Referenced, 1);
                    _clock.RequireFresh();
                    return held.Value;
                }

                if (!counted)
                {
                    if (entry.Value is null)
                        _metrics.Miss();
                    else
                        _metrics.Wait();
                    counted = true;
                }

                if (entry.Load is null)
                {
                    if (entry.Value is null && _queuedFirstLoads >= _options.MaximumPendingLoads)
                    {
                        if (_entries.TryGetValue(key, out var empty) && empty == entry) Remove(entry);
                        throw Rejected();
                    }

                    Schedule(entry, new Load { First = entry.Value is null });
                }

                pending = entry.Load!.Done.Task;
            }

            var remaining = _options.WaitTimeout - _time.GetElapsedTime(deadline);
            if (remaining <= TimeSpan.Zero)
                throw TimedOut();

            Outcome outcome;
            try
            {
                outcome = await pending.WaitAsync(remaining, _time, cancellationToken);
            }
            catch (TimeoutException)
            {
                throw TimedOut();
            }

            if (outcome.Failure is { } failure)
                throw failure;
            if (outcome.NotFound && outcome.Epoch == epoch && outcome.Changes >= required)
            {
                _clock.RequireFresh();
                return null;
            }
        }
    }

    public Task ReloadAsync(CancellationToken cancellationToken)
    {
        lock (_gate) Clear();
        return Task.CompletedTask;
    }

    private void Clear()
    {
        Volatile.Write(ref _epoch, _epoch + 1);
        foreach (var entry in _entries.Values) entry.Removed = true;
        // Loads that have not started complete without reading; their waiters retry against the new epoch.
        foreach (var entry in _queue.Concat(_deferred))
            if (entry.Load is { Started: false } load)
                load.Done.TrySetResult(new() { Changes = load.Changes, Epoch = load.Epoch });

        _entries.Clear();
        _index.Clear();
        _queue.Clear();
        _deferred.Clear();
        _ring.Clear();
        _hand = 0;
        _queuedFirstLoads = 0;
        Volatile.Write(ref _bytes, 0);
    }

    public void Apply(ChangeFeedTick tick)
    {
        lock (_gate)
        {
            var affected = new HashSet<Entry>();
            foreach (var row in tick.Rows)
            {
                _rowTags.Clear();
                _source.Changed(row, _rowTags);
                if (_rowTags.Contains(SnapshotTag.All))
                {
                    // Dropping is cheaper than refreshing every held value; values reload on demand within the pending bound.
                    Clear();
                    affected.Clear();
                    continue;
                }

                foreach (var tag in _rowTags)
                    if (_index.TryGetValue(tag, out var entries))
                        foreach (var entry in entries)
                            if (tag.Observed)
                                Retain(entry, row);
                            else
                                Affect(entry, row, affected);

                // A running load may have read the state before this row; its tags are not indexed yet.
                foreach (var entry in _running)
                    if (!entry.Removed && _source.MayAffectLoading(entry.Key, row))
                        Affect(entry, row, affected);
            }

            foreach (var entry in affected)
            {
                Interlocked.Increment(ref entry.Changes);
                // Held values refresh without waiting for a request, so a hot key is warm again before its next use.
                if (entry.Value is not null && entry.Load is null)
                    Schedule(entry, new Load());
            }

            RetryDeferred();
            Pump();
        }
    }

    // Refreshes that waited for missing rows retry when rows arrive and when the deadline timer fires; past the wait deadline they
    // load in full.
    private void RetryDeferred()
    {
        foreach (var entry in _deferred)
        {
            if (entry.Removed || entry.Load is null)
                continue;

            if (_time.GetElapsedTime(entry.DeferredSince) is var deferred && deferred >= _options.WaitTimeout)
            {
                entry.FullLoad = true;
                _logger.DeferredRefreshTimedOut(_name, entry.Key, deferred);
            }

            _queue.Enqueue(entry);
        }

        _deferred.Clear();
    }

    private void RetryOnDeadline()
    {
        lock (_gate)
        {
            _retryArmed = false;
            RetryDeferred();
            Pump();
        }
    }

    private void Affect(Entry entry, ChangeFeedRow row, HashSet<Entry> affected)
    {
        affected.Add(entry);
        Retain(entry, row);
    }

    private static void Retain(Entry entry, ChangeFeedRow row)
    {
        if (ReferenceEquals(entry.LastRow, row)) return;
        entry.LastRow = row;
        if (entry.Rows.Count >= MaximumRetainedRows)
        {
            entry.RowStart += entry.Rows.Count;
            entry.Rows.Clear();
            entry.FullLoad = true;
        }

        entry.Rows.Add(row);
    }

    private void Schedule(Entry entry, Load load)
    {
        entry.Load = load;
        if (load.First) _queuedFirstLoads++;
        _queue.Enqueue(entry);
        Pump();
    }

    private void Pump()
    {
        while (_running.Count < _options.LoadSlots && _queue.TryDequeue(out var entry))
        {
            if (entry.Removed || entry.Load is not { Started: false } load)
                continue;

            if (load.First)
            {
                load.First = false;
                _queuedFirstLoads--;
            }

            // The change count is recorded before the source opens its transaction: rows applied after this point are rebuilt.
            load.Started = true;
            load.Changes = Volatile.Read(ref entry.Changes);
            load.Epoch = _epoch;
            load.RowsUpTo = entry.RowStart + entry.Rows.Count;
            // A refresh needs the held value of this epoch and every row applied since it was built.
            load.Current = entry.Value is { } held && held.Epoch == _epoch && !entry.FullLoad && entry.Rows.Count > 0 ? held.Value : null;
            load.Rows = load.Current is null ? null : entry.Rows.ToArray();
            _running.Add(entry);
            _metrics.LoadStarted();
            _ = RunAsync(entry, load);
        }
    }

    private async Task RunAsync(Entry entry, Load load)
    {
        // Yield so the scheduler releases the writer lock before the source runs.
        await Task.Yield();
        var started = _time.GetTimestamp();
        TValue? value = null;
        var pending = false;
        long size = 0;
        SnapshotTag[] tags = [];
        OperationFailure? failure = null;
        try
        {
            using var timeout = new CancellationTokenSource(_options.LoadTimeout, _time);
            // A held value with retained rows is refreshed from them; otherwise the value loads in full.
            var refresh = load.Current is { } current
                ? await _source.RefreshAsync(entry.Key, current, load.Rows!, timeout.Token)
                : null;
            if (refresh is { Pending: true })
                pending = true;
            else
                value = refresh is not null ? refresh.Value : await _source.LoadAsync(entry.Key, _options.MaximumBytes, timeout.Token);


            if (value is not null)
            {
                size = _source.Size(value);
                var list = new List<SnapshotTag>();
                _source.Tags(entry.Key, value, list);
                tags = [.. list.Distinct()];
            }
        }
        catch (Exception error)
        {
            _logger.LoadFailed(error, _name);
            failure = error is OperationFailure { Code: FailureCode.ResourceExhausted } exhausted ? exhausted
                : new OperationFailure(FailureCode.Unavailable, "Authority state could not be loaded; retry the operation.");
        }
        finally
        {
            _metrics.LoadCompleted(_time.GetElapsedTime(started));
            Complete(entry, load, value, pending, tags, size, failure);
        }
    }

    private void Complete(Entry entry, Load load, TValue? value, bool pending, SnapshotTag[] tags, long size, OperationFailure? failure)
    {
        lock (_gate)
        {
            _running.Remove(entry);
            var current = !entry.Removed && load.Epoch == _epoch;

            // A refresh that waits for missing rows is deferred.
            if (current && failure is null && pending)
            {
                // Waiters stay attached to this load. Rows applied while it ran may be the ones it waited for, so the deferred refreshes start
                // again at once; otherwise they wait for the next rows or the deadline.
                load.Started = false;
                if (entry.DeferredSince == 0)
                    entry.DeferredSince = _time.GetTimestamp();
                _deferred.Add(entry);
                if (entry.RowStart + entry.Rows.Count > load.RowsUpTo)
                    RetryDeferred();
                else if (!_retryArmed)
                {
                    _retryArmed = true;
                    _retry.Change(_options.WaitTimeout, Timeout.InfiniteTimeSpan);
                }

                Pump();
                return;
            }

            entry.DeferredSince = 0;
            if (entry.Load == load)
                entry.Load = null;

            // A load of the current epoch installs a found value that fits the store and is not older than the held one.
            if (current && failure is null)
            {
                var bytes = EntryOverhead + size + TagOverhead * tags.Length;
                if (value is null)
                    Remove(entry);
                else if (bytes > _options.MaximumBytes)
                {
                    // A previous value cannot be served past the change; holding it would only refresh it again.
                    Remove(entry);
                    failure = new(FailureCode.ResourceExhausted, "The value exceeds the configured snapshot store capacity.");
                }
                else if (entry.Value is not { } held || load.Changes >= held.Built)
                    Install(entry, load, value, tags, bytes);

                // A change during the load needs another one; the value serves only requests that arrived before it.
                if (!entry.Removed && entry.Value is { } installed && installed.Built < Volatile.Read(ref entry.Changes) && entry.Load is null)
                    Schedule(entry, new Load());
            }

            // An entry without a value or load holds nothing; the next request starts again.
            if (!entry.Removed && entry.Value is null && entry.Load is null)
                Remove(entry);
            if (failure is not null)
                _metrics.Failed();

            load.Done.TrySetResult(new()
            {
                NotFound = current && failure is null && value is null,
                Changes = load.Changes,
                Epoch = load.Epoch,
                Failure = failure
            });
            Pump();
        }
    }

    private void Install(Entry entry, Load load, TValue value, SnapshotTag[] tags, long bytes)
    {
        if (entry.Value is { } previous) Volatile.Write(ref _bytes, _bytes - previous.Bytes);
        Unindex(entry);
        entry.Tags = tags;
        foreach (var tag in tags)
        {
            if (!_index.TryGetValue(tag, out var entries)) _index.Add(tag, entries = []);
            entries.Add(entry);
        }

        entry.Value = new() { Value = value, Built = load.Changes, Epoch = load.Epoch, Bytes = bytes };
        Volatile.Write(ref _bytes, _bytes + bytes);
        // A full load clears the need for one unless rows applied during it were dropped at the retention limit.
        if (load.Current is null && entry.RowStart <= load.RowsUpTo) entry.FullLoad = false;
        // Rows the load reflected are consumed; rows applied during it remain for the next refresh.
        var consumed = (int)Math.Clamp(load.RowsUpTo - entry.RowStart, 0, entry.Rows.Count);
        entry.Rows.RemoveRange(0, consumed);
        entry.RowStart += consumed;
        if (entry.Rows.Count == 0) entry.LastRow = null;
        if (entry.Ring < 0)
        {
            entry.Ring = _ring.Count;
            _ring.Add(entry);
        }

        Volatile.Write(ref entry.Referenced, 1);
        Evict(entry);
    }

    // CLOCK: a referenced entry gets a second chance; entries with a load in progress are kept.
    private void Evict(Entry keep)
    {
        var budget = 2 * _ring.Count + 1;
        while (_bytes > _options.MaximumBytes && _ring.Count > 1 && budget-- > 0)
        {
            if (_hand >= _ring.Count) _hand = 0;
            var entry = _ring[_hand];
            if (entry == keep || entry.Load is not null) _hand++;
            else if (Volatile.Read(ref entry.Referenced) != 0)
            {
                Volatile.Write(ref entry.Referenced, 0);
                _hand++;
            }
            else
            {
                Remove(entry);
                _metrics.Evicted();
            }
        }
    }

    private void Remove(Entry entry)
    {
        entry.Removed = true;
        _entries.TryRemove(new KeyValuePair<TKey, Entry>(entry.Key, entry));
        Unindex(entry);
        if (entry.Value is { } held) Volatile.Write(ref _bytes, _bytes - held.Bytes);
        if (entry.Ring >= 0)
        {
            var last = _ring[^1];
            _ring[entry.Ring] = last;
            last.Ring = entry.Ring;
            _ring.RemoveAt(_ring.Count - 1);
            entry.Ring = -1;
        }
    }

    private void Unindex(Entry entry)
    {
        foreach (var tag in entry.Tags)
            if (_index.TryGetValue(tag, out var entries) && entries.Remove(entry) && entries.Count == 0)
                _index.Remove(tag);
        entry.Tags = [];
    }

    private OperationFailure Rejected()
    {
        _metrics.Rejected();
        return new(FailureCode.ResourceExhausted, "Too many snapshot loads are pending; retry the operation.");
    }

    private OperationFailure TimedOut()
    {
        _metrics.Rejected();
        return new(FailureCode.Unavailable, "The snapshot load did not finish in time; retry the operation.");
    }

    public void Dispose()
    {
        _retry.Dispose();
        _metrics.Dispose();
    }

    private sealed class Held
    {
        public required TValue Value { get; init; }
        public required long Built { get; init; }
        public required long Epoch { get; init; }
        public required long Bytes { get; init; }
    }

    private readonly record struct Outcome
    {
        public bool NotFound { get; init; }
        public long Changes { get; init; }
        public long Epoch { get; init; }
        public OperationFailure? Failure { get; init; }
    }

    private sealed class Load
    {
        public readonly TaskCompletionSource<Outcome> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool First;
        public bool Started;
        public long Changes;
        public long Epoch;
        public long RowsUpTo;
        public TValue? Current;
        public ChangeFeedRow[]? Rows;
    }

    private sealed class Entry(TKey key)
    {
        public readonly TKey Key = key;
        // Read without the lock by hits; replaced only under it.
        public volatile Held? Value;
        // Rows applied to this key; advanced under the lock and read without it.
        public long Changes;
        public int Referenced;
        // The remaining fields are guarded by the writer lock.
        public Load? Load;
        public bool Removed;
        public bool FullLoad;
        public long DeferredSince;
        public SnapshotTag[] Tags = [];
        public int Ring = -1;
        public readonly List<ChangeFeedRow> Rows = [];
        public long RowStart;
        public ChangeFeedRow? LastRow;
    }
}

internal static partial class SnapshotStoreLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Snapshot load for {Store} failed; the next request retries it.")]
    internal static partial void LoadFailed(this ILogger logger, Exception error, string store);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Snapshot refresh for {Store} key {Key} waited {Elapsed} for missing change rows; it loads the value in full.")]
    internal static partial void DeferredRefreshTimedOut(this ILogger logger, string store, object key, TimeSpan elapsed);
}
