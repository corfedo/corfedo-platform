using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Snapshots;
using Corfedo.Testing.Changes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Corfedo.Runtime.Tests.Snapshots;

public sealed class SnapshotStoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static SnapshotStore<string, TestValue> Store(TestSource source, SnapshotStoreOptions? options = null, ChangeFeedClock? clock = null,
        string name = "test", ILogger<SnapshotStore<string, TestValue>>? logger = null) =>
        new(name, TestSource.Kinds, source, options ?? new(), clock ?? FeedClocks.Fresh(), TimeProvider.System, logger ?? NullLogger<SnapshotStore<string, TestValue>>.Instance);

    private static ChangeFeedRow Row(string key, ChangeKind kind = ChangeKind.ClientConnection) => new() { Kind = kind, Key = key };

    private static void Tick(SnapshotStore<string, TestValue> store, params ChangeFeedRow[] rows) =>
        store.Apply(new() { DatabaseNow = DateTimeOffset.UtcNow, Rows = rows });

    private static ChangeFeedRow Change(TestSource source, SnapshotStore<string, TestValue> store, string key)
    {
        source.Put(key, source.Version(key) + 1);
        var row = Row(key);
        Tick(store, row);
        return row;
    }

    private static async Task<FailureCode> FailureOf(ValueTask<TestValue?> pending) =>
        (await Assert.ThrowsAsync<OperationFailure>(async () => await pending)).Code;

    private static async Task NoCallAsync(TestSource source)
    {
        await Task.Delay(50, Ct);
        Assert.Empty(source.Calls);
    }

    [Fact]
    public async Task A_hit_takes_no_lock_and_allocates_nothing()
    {
        var source = new TestSource();
        source.Put("a", 1);
        using var store = Store(source);
        await store.GetAsync("a", Ct);
        var gate = (Lock)typeof(SnapshotStore<string, TestValue>).GetField("_gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(store)!;
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = Task.Run(() => { lock (gate) { held.Set(); release.Wait(); } }, Ct);
        held.Wait(Ct);
        var hit = store.GetAsync("a", Ct);
        Assert.True(hit.IsCompletedSuccessfully);
        release.Set();
        await holder;
        Assert.Equal(0, AllocatedByHits(store, 100));
        Assert.Equal(0, AllocatedByHits(store, 10_000));
    }

    // Completed hits are read synchronously; awaiting would measure the test's own state machine.
    private static long AllocatedByHits(SnapshotStore<string, TestValue> store, int count)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < count; i++)
            if (store.GetAsync("a", Ct) is not { IsCompletedSuccessfully: true }) return -1;
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [Fact]
    public async Task A_change_during_a_load_serves_earlier_requests_and_rebuilds_at_once_for_later_ones()
    {
        var source = new TestSource { Hold = true };
        source.Put("a", 1);
        using var store = Store(source);
        var early = store.GetAsync("a", Ct).AsTask();
        var first = await source.NextAsync();
        Change(source, store, "a");
        var late = store.GetAsync("a", Ct).AsTask();
        first.Release.SetResult();
        Assert.Equal(1, (await early)!.Version);
        var rebuild = await source.NextAsync();
        Assert.False(late.IsCompleted);
        rebuild.Release.SetResult();
        Assert.Equal(2, (await late)!.Version);
        // A row for another key does not fence a running load.
        source.Put("b", 1);
        var other = store.GetAsync("b", Ct).AsTask();
        var load = await source.NextAsync();
        Change(source, store, "c");
        load.Release.SetResult();
        Assert.Equal(1, (await other)!.Version);
        await NoCallAsync(source);
    }

    [Fact]
    public async Task Held_values_refresh_without_requests_and_requests_after_a_change_wait_for_the_refresh()
    {
        var source = new TestSource();
        source.Put("a", 1);
        using var store = Store(source);
        Assert.Equal(1, (await store.GetAsync("a", Ct))!.Version);
        source.Calls.Clear();
        source.Hold = true;
        Change(source, store, "a");
        var refresh = await source.NextAsync();
        var waiting = store.GetAsync("a", Ct);
        Assert.False(waiting.IsCompleted);
        refresh.Release.SetResult();
        Assert.Equal(2, (await waiting)!.Version);
        Assert.True(store.GetAsync("a", Ct).IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Concurrent_requests_share_one_load_that_a_cancelled_request_does_not_end()
    {
        var source = new TestSource { Hold = true };
        source.Put("a", 1);
        using var store = Store(source);
        using var cancelled = new CancellationTokenSource();
        var abandoned = store.GetAsync("a", cancelled.Token).AsTask();
        var waiters = Enumerable.Range(0, 8).Select(_ => store.GetAsync("a", Ct).AsTask()).ToArray();
        var load = await source.NextAsync();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        load.Release.SetResult();
        Assert.All(await Task.WhenAll(waiters), x => Assert.Equal(1, x!.Version));
        await NoCallAsync(source);
    }

    [Fact]
    public async Task Loads_run_in_arrival_order_within_the_slot_bound()
    {
        var source = new TestSource { Hold = true };
        using var store = Store(source, new() { LoadSlots = 2 });
        var keys = new[] { "k1", "k2", "k3", "k4", "k5" };
        foreach (var key in keys) source.Put(key, 1);
        var first = store.GetAsync(keys[0], Ct).AsTask();
        var running = new Queue<TestSource.Call>([await source.NextAsync()]);
        // Establish the first source call before admitting a concurrent one; queued loads still have to enter in order.
        var pending = new[] { first }.Concat(keys.Skip(1).Select(key => store.GetAsync(key, Ct).AsTask())).ToArray();
        running.Enqueue(await source.NextAsync());
        var order = running.Select(x => x.Key).ToList();
        Assert.Equal(["k1", "k2"], order);
        await NoCallAsync(source);
        // Each completed load admits exactly the next key in arrival order.
        while (running.Count > 0)
        {
            running.Dequeue().Release.SetResult();
            if (order.Count == keys.Length) continue;
            var next = await source.NextAsync();
            order.Add(next.Key);
            running.Enqueue(next);
        }
        Assert.Equal(keys, order);
        await Task.WhenAll(pending);
    }

    [Fact]
    public async Task The_pending_bound_and_the_wait_deadline_fail_only_the_waiting_request()
    {
        var source = new TestSource { Hold = true };
        foreach (var key in new[] { "a", "b", "c", "d" }) source.Put(key, 1);
        using var store = Store(source, new() { LoadSlots = 1, MaximumPendingLoads = 2, WaitTimeout = TimeSpan.FromMilliseconds(300) });
        var a = store.GetAsync("a", Ct).AsTask();
        var load = await source.NextAsync();
        var b = store.GetAsync("b", Ct).AsTask();
        var c = store.GetAsync("c", Ct).AsTask();
        Assert.Equal(FailureCode.ResourceExhausted, await FailureOf(store.GetAsync("d", Ct)));
        foreach (var waiter in new[] { a, b, c })
            Assert.Equal(FailureCode.Unavailable, (await Assert.ThrowsAsync<OperationFailure>(() => waiter)).Code);
        // The shared loads continue past their waiters' deadlines and install.
        load.Release.SetResult();
        (await source.NextAsync()).Release.SetResult();
        (await source.NextAsync()).Release.SetResult();
        await Eventually(() => store.GetAsync("c", Ct).IsCompletedSuccessfully);
        Assert.True(store.GetAsync("a", Ct).IsCompletedSuccessfully);
    }

    [Fact]
    public async Task A_failed_load_reaches_its_waiters_and_the_next_request_retries_without_serving_a_value_past_its_change()
    {
        var source = new TestSource { Failure = new InvalidOperationException("database down") };
        source.Put("a", 1);
        using var store = Store(source);
        Assert.Equal(FailureCode.Unavailable, await FailureOf(store.GetAsync("a", Ct)));
        source.Failure = null;
        Assert.Equal(1, (await store.GetAsync("a", Ct))!.Version);
        source.Failure = new InvalidOperationException("database down");
        Change(source, store, "a");
        Assert.Equal(FailureCode.Unavailable, await FailureOf(store.GetAsync("a", Ct)));
        source.Failure = null;
        Assert.Equal(2, (await store.GetAsync("a", Ct))!.Version);
    }

    [Fact]
    public async Task Not_found_is_returned_and_never_retained()
    {
        var source = new TestSource();
        using var store = Store(source);
        Assert.Null(await store.GetAsync("missing", Ct));
        Assert.Null(await store.GetAsync("missing", Ct));
        Assert.Equal(2, source.Calls.Count);
        source.Calls.Clear();
        source.Put("a", 1);
        await store.GetAsync("a", Ct);
        source.Delete("a");
        Tick(store, Row("a"));
        Assert.Null(await store.GetAsync("a", Ct));
        source.Calls.Clear();
        Assert.Null(await store.GetAsync("a", Ct));
        Assert.Single(source.Calls);
    }

    [Fact]
    public async Task The_tag_index_follows_installation_replacement_and_eviction()
    {
        var source = new TestSource();
        source.Put("a", 1, "g1");
        using var store = Store(source, new() { MaximumBytes = 1024 * 1024 });
        await store.GetAsync("a", Ct);
        source.Calls.Clear();
        Tick(store, Row("g1", ChangeKind.GroupAccess));
        await source.NextAsync();
        await Eventually(() => store.GetAsync("a", Ct).IsCompletedSuccessfully);
        source.Put("a", 2, "g2");
        Tick(store, Row("a"));
        await source.NextAsync();
        await Eventually(() => store.GetAsync("a", Ct) is { IsCompletedSuccessfully: true, Result.Group: "g2" });
        Tick(store, Row("g1", ChangeKind.GroupAccess));
        await NoCallAsync(source);
        Assert.True(store.GetAsync("a", Ct).IsCompletedSuccessfully);
        Tick(store, Row("g2", ChangeKind.GroupAccess));
        await source.NextAsync();
    }

    [Fact]
    public async Task Clock_eviction_keeps_the_budget_and_spares_recently_used_values()
    {
        const string name = nameof(Clock_eviction_keeps_the_budget_and_spares_recently_used_values);
        var source = new TestSource { ValueBytes = 400 * 1024 };
        foreach (var key in new[] { "a", "b", "c", "d" }) source.Put(key, 1);
        using var store = Store(source, new() { MaximumBytes = 1024 * 1024 }, name: name);
        using var metrics = new MetricCapture(name);
        await store.GetAsync("a", Ct);
        await store.GetAsync("b", Ct);
        await store.GetAsync("c", Ct);
        Assert.Equal(1, metrics.Sum("corfedo.snapshots.evictions"));
        var held = new[] { "a", "b", "c" }.Where(key => Held(store, key)).ToArray();
        Assert.Equal(2, held.Length);
        Assert.Contains("c", held);
        // A value used since the last sweep survives the next eviction.
        var survivor = held.First(key => key != "c");
        await store.GetAsync(survivor, Ct);
        await store.GetAsync("d", Ct);
        Assert.True(Held(store, survivor));
        Assert.True(Held(store, "d"));
        Assert.Equal(2, metrics.Sum("corfedo.snapshots.evictions"));
        metrics.Observe();
        Assert.InRange(metrics.Last("corfedo.snapshots.bytes"), 1, 1024 * 1024);
        // An evicted key's rows start no load.
        source.Calls.Clear();
        foreach (var key in new[] { "a", "b", "c" }.Except([survivor])) Tick(store, Row(key));
        await NoCallAsync(source);
    }

    private static bool Held(SnapshotStore<string, TestValue> store, string key)
    {
        var entries = (System.Collections.IDictionary)typeof(SnapshotStore<string, TestValue>)
            .GetField("_entries", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(store)!;
        return entries.Contains(key);
    }

    [Fact]
    public async Task A_change_to_every_value_drops_every_entry_and_fences_running_loads()
    {
        var source = new TestSource();
        source.Put("a", 1);
        source.Put("b", 1);
        source.Put("c", 1);
        using var store = Store(source);
        await store.GetAsync("a", Ct);
        await store.GetAsync("b", Ct);
        source.Calls.Clear();
        source.Hold = true;
        var running = store.GetAsync("c", Ct).AsTask();
        var load = await source.NextAsync();
        source.Put("a", 2);
        source.Put("b", 2);
        source.Put("c", 2);
        Tick(store, new ChangeFeedRow { Kind = ChangeKind.ConnectionConfiguration, Key = Guid.NewGuid().ToString() });
        Assert.False(Held(store, "a"));
        Assert.False(Held(store, "b"));
        await NoCallAsync(source);
        // The load that read before the change installs nothing; its waiter loads again.
        source.Hold = false;
        load.Release.SetResult();
        Assert.Equal(2, (await running)!.Version);
        source.Calls.Clear();
        Assert.Equal(2, (await store.GetAsync("a", Ct))!.Version);
        Assert.Equal(2, (await store.GetAsync("b", Ct))!.Version);
        Assert.Equal(["a", "b"], source.Calls.Select(x => x.Key).Order());
    }

    [Fact]
    public async Task A_reload_starts_a_new_epoch_that_older_values_and_loads_never_serve()
    {
        var source = new TestSource();
        source.Put("a", 1);
        using var store = Store(source);
        await store.GetAsync("a", Ct);
        source.Put("a", 2);
        await store.ReloadAsync(Ct);
        Assert.Equal(2, (await store.GetAsync("a", Ct))!.Version);
        source.Calls.Clear();
        source.Hold = true;
        source.Put("b", 1);
        var waiting = store.GetAsync("b", Ct).AsTask();
        var old = await source.NextAsync();
        await store.ReloadAsync(Ct);
        source.Put("b", 2);
        old.Release.SetResult();
        (await source.NextAsync()).Release.SetResult();
        Assert.Equal(2, (await waiting)!.Version);
    }

    [Fact]
    public async Task Refreshes_receive_exactly_the_rows_since_the_value_was_built()
    {
        var seen = new List<IReadOnlyList<ChangeFeedRow>>();
        var source = new TestSource();
        source.Refresh = (key, current, rows) =>
        {
            lock (seen) seen.Add(rows);
            return new(current with { Version = source.Version(key) }, false);
        };
        source.Put("a", 1);
        using var store = Store(source);
        await store.GetAsync("a", Ct);
        source.Calls.Clear();
        source.Hold = true;
        var first = Change(source, store, "a");
        var running = await source.NextAsync();
        var second = Change(source, store, "a");
        var third = Change(source, store, "a");
        running.Release.SetResult();
        (await source.NextAsync()).Release.SetResult();
        Assert.Equal(4, (await store.GetAsync("a", Ct))!.Version);
        Assert.Equal([[first], [second, third]], seen.Select(x => x.ToArray()));
        // A null refresh runs a full load.
        source.Hold = false;
        source.Refresh = (_, _, _) => null;
        source.Calls.Clear();
        Change(source, store, "a");
        Assert.Equal(5, (await store.GetAsync("a", Ct))!.Version);
        Assert.Single(source.Calls, x => x.Rows is null);
    }

    // Observed rows start no refresh and make no request wait; the next refresh receives them in order with its own rows.
    [Fact]
    public async Task Observed_rows_reach_the_next_refresh_without_starting_one()
    {
        var seen = new List<IReadOnlyList<ChangeFeedRow>>();
        var source = new TestSource { ObserveSessions = true };
        source.Refresh = (key, current, rows) =>
        {
            lock (seen) seen.Add(rows);
            return new(current with { Version = source.Version(key) }, false);
        };
        source.Put("a", 1);
        using var store = Store(source);
        var initial = await store.GetAsync("a", Ct);
        source.Calls.Clear();
        var observed = Row("a", ChangeKind.SessionSecurity);
        Tick(store, observed, Row("b", ChangeKind.SessionSecurity));
        Assert.Same(initial, await store.GetAsync("a", Ct));
        await NoCallAsync(source);
        var changed = Change(source, store, "a");
        Assert.Equal(2, (await store.GetAsync("a", Ct))!.Version);
        Assert.Equal([[observed, changed]], seen.Select(x => x.ToArray()));
    }

    [Fact]
    public async Task Rows_dropped_at_the_retention_limit_require_a_full_load_until_one_installs()
    {
        var source = new TestSource { Refresh = (key, current, _) => new(current with { Version = 0 }, false) };
        source.Put("a", 1);
        using var store = Store(source);
        await store.GetAsync("a", Ct);
        source.Calls.Clear();
        source.Hold = true;
        source.Failure = new InvalidOperationException("database down");
        source.Put("a", 2);
        Tick(store, [.. Enumerable.Range(0, 4097).Select(_ => Row("a"))]);
        var load = await source.NextAsync();
        Assert.Null(load.Rows);
        var waiting = store.GetAsync("a", Ct);
        load.Release.SetResult();
        Assert.Equal(FailureCode.Unavailable, await FailureOf(waiting));
        // The failed full load leaves only rows after the dropped ones; a delta over them would miss the dropped changes.
        source.Failure = null;
        source.Hold = false;
        Assert.Equal(2, (await store.GetAsync("a", Ct))!.Version);
        Assert.All(source.Calls, x => Assert.Null(x.Rows));
    }

    [Fact]
    public async Task A_refreshed_value_above_the_budget_fails_and_is_not_held_or_reloaded()
    {
        var source = new TestSource();
        source.Put("a", 1);
        using var store = Store(source, new() { MaximumBytes = 1024 * 1024 });
        await store.GetAsync("a", Ct);
        source.Calls.Clear();
        source.ValueBytes = 2 * 1024 * 1024;
        Change(source, store, "a");
        await source.NextAsync();
        await NoCallAsync(source);
        Assert.False(Held(store, "a"));
        Assert.Equal(FailureCode.ResourceExhausted, await FailureOf(store.GetAsync("a", Ct)));
    }

    [Fact]
    public async Task A_pending_refresh_retries_on_the_next_rows_and_falls_back_to_a_full_load_at_the_wait_deadline_with_a_warning()
    {
        var source = new TestSource();
        var answers = new Queue<bool>([true, false]);
        source.Refresh = (key, current, _) => answers.Dequeue() ? SnapshotRefresh<TestValue>.Wait : new(current with { Version = source.Version(key) }, false);
        source.Put("a", 1);
        var logger = new LogCapture();
        using var store = Store(source, new() { WaitTimeout = TimeSpan.FromMilliseconds(500) }, name: "deferred", logger: logger);
        await store.GetAsync("a", Ct);
        Change(source, store, "a");
        var waiting = store.GetAsync("a", Ct).AsTask();
        await Eventually(() => answers.Count == 1);
        await Task.Delay(30, Ct);
        Assert.False(waiting.IsCompleted);
        // Rows of the source's kinds retry it, whichever key they change.
        Tick(store, Row("unrelated"));
        Assert.Equal(2, (await waiting)!.Version);
        Assert.Empty(logger.Entries);
        // A gap that persists to the wait deadline is closed by a full load without further rows, and the store says why it loaded in full.
        source.Refresh = (_, _, _) => SnapshotRefresh<TestValue>.Wait;
        source.Calls.Clear();
        Change(source, store, "a");
        await Eventually(() => store.GetAsync("a", Ct) is { IsCompletedSuccessfully: true, Result.Version: 3 });
        Assert.Contains(source.Calls, x => x.Rows is null);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Equal("deferred", entry.State["Store"]);
        Assert.Equal("a", entry.State["Key"]);
        Assert.True((TimeSpan)entry.State["Elapsed"]! >= TimeSpan.FromMilliseconds(500));
    }

    // Rows applied while a refresh ran may be the ones it waited for; it starts again at once instead of waiting for further rows.
    [Fact]
    public async Task A_pending_refresh_retries_at_once_when_rows_arrived_while_it_ran()
    {
        var source = new TestSource();
        using var store = Store(source, new() { WaitTimeout = TimeSpan.FromSeconds(30) });
        source.Put("a", 1);
        await store.GetAsync("a", Ct);
        var first = true;
        source.Refresh = (key, current, _) =>
        {
            if (!first) return new(current with { Version = source.Version(key) }, false);
            first = false;
            Change(source, store, "a");
            return SnapshotRefresh<TestValue>.Wait;
        };
        Change(source, store, "a");
        Assert.Equal(3, (await store.GetAsync("a", Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct))!.Version);
    }

    [Fact]
    public async Task A_stale_feed_fails_before_and_after_a_load()
    {
        var time = new ManualTime();
        var feed = new ChangeFeedOptions();
        var clock = FeedClocks.Fresh(feed, time);
        var source = new TestSource();
        source.Put("a", 1);
        source.Put("b", 1);
        using var store = Store(source, clock: clock);
        await store.GetAsync("a", Ct);
        time.Advance(feed.Staleness);
        Assert.Equal(FailureCode.Unavailable, (Assert.Throws<OperationFailure>(() => store.GetAsync("a", Ct))).Code);
        Assert.Equal(FailureCode.Unavailable, await FailureOf(store.GetAsync("b", Ct)));
        FeedClocks.Read(clock, time);
        source.Calls.Clear();
        source.Hold = true;
        var waiting = store.GetAsync("b", Ct).AsTask();
        var load = await source.NextAsync();
        time.Advance(feed.Staleness);
        load.Release.SetResult();
        Assert.Equal(FailureCode.Unavailable, (await Assert.ThrowsAsync<OperationFailure>(() => waiting)).Code);
    }

    [Fact]
    public async Task Metrics_count_hits_misses_waits_loads_and_rejections_by_store_name_only()
    {
        const string name = nameof(Metrics_count_hits_misses_waits_loads_and_rejections_by_store_name_only);
        var source = new TestSource();
        using var metrics = new MetricCapture(name);
        source.Put("a", 1);
        using var store = Store(source, new() { MaximumPendingLoads = 1, LoadSlots = 1 }, name: name);
        await store.GetAsync("a", Ct);
        await store.GetAsync("a", Ct);
        Change(source, store, "a");
        await store.GetAsync("a", Ct);
        source.Hold = true;
        var held = store.GetAsync("b", Ct).AsTask();
        await source.NextAsync();
        var queued = store.GetAsync("c", Ct).AsTask();
        Assert.Equal(FailureCode.ResourceExhausted, await FailureOf(store.GetAsync("d", Ct)));
        metrics.Observe();
        Assert.True(metrics.Sum("corfedo.snapshots.hits") >= 1);
        // a, b, c and d, although the pending bound refused d.
        Assert.Equal(4, metrics.Sum("corfedo.snapshots.misses"));
        Assert.True(metrics.Sum("corfedo.snapshots.loads") >= 3);
        Assert.Equal(1, metrics.Sum("corfedo.snapshots.rejections"));
        Assert.Equal(1, metrics.Last("corfedo.snapshots.queue"));
        Assert.All(metrics.Tags, x => Assert.Equal("store", x.Key));
        _ = held; _ = queued;
    }

    [Fact]
    public async Task Metric_capture_ignores_other_stores_and_snapshots_tags_during_concurrent_measurements()
    {
        var name = nameof(Metric_capture_ignores_other_stores_and_snapshots_tags_during_concurrent_measurements);
        using var metrics = new MetricCapture(name);
        using var meter = new Meter("Corfedo.Snapshots");
        var counter = meter.CreateCounter<long>("corfedo.snapshots.loads");
        counter.Add(1, new KeyValuePair<string, object?>("store", "other"), new("tenant", "unrelated"));
        Assert.Empty(metrics.Tags);
        Assert.Equal(0, metrics.Sum(counter.Name));

        var tag = new KeyValuePair<string, object?>("store", name);
        counter.Add(1, tag);
        var tags = metrics.Tags;
        using var iterator = tags.GetEnumerator();
        Assert.True(iterator.MoveNext());
        await Task.Run(() => counter.Add(1, tag), Ct);
        Assert.False(iterator.MoveNext());
        Assert.Equal(tag, Assert.Single(tags));
        Assert.Equal(2, metrics.Tags.Count);
        Assert.Equal(2, metrics.Sum(counter.Name));
    }

    [Fact]
    public async Task Randomized_interleavings_never_return_a_value_older_than_an_observed_change()
    {
        foreach (var seed in Enumerable.Range(1, 8))
        {
            var random = new Random(seed);
            var source = new TestSource { Hold = true, ValueBytes = 200 * 1024 };
            var keys = new[] { "a", "b", "c", "d", "e", "f" };
            foreach (var key in keys) source.Put(key, 0);
            using var store = Store(source, new() { MaximumBytes = 1024 * 1024, LoadSlots = 2, WaitTimeout = TimeSpan.FromSeconds(10) });
            // The version whose row has been applied for each key; a request started after it must see at least it.
            var applied = keys.ToDictionary(x => x, _ => 0);
            var requests = new List<(Task<TestValue?> Result, string Key, int Observed)>();
            var calls = new List<TestSource.Call>();
            for (var step = 0; step < 400; step++)
            {
                while (source.Calls.TryDequeue(out var call)) calls.Add(call);
                switch (random.Next(4))
                {
                    case 0:
                        var key = keys[random.Next(keys.Length)];
                        requests.Add((store.GetAsync(key, Ct).AsTask(), key, applied[key]));
                        break;
                    case 1:
                        var changed = keys[random.Next(keys.Length)];
                        source.Put(changed, source.Version(changed) + 1);
                        Tick(store, Row(changed));
                        applied[changed] = source.Version(changed);
                        break;
                    case 2 when calls.Count > 0:
                        var index = random.Next(calls.Count);
                        calls[index].Release.SetResult();
                        calls.RemoveAt(index);
                        break;
                    default:
                        await Task.Yield();
                        break;
                }
            }
            source.Hold = false;
            while (requests.Any(x => !x.Result.IsCompleted))
            {
                while (source.Calls.TryDequeue(out var call)) calls.Add(call);
                foreach (var call in calls) call.Release.TrySetResult();
                calls.Clear();
                await Task.Delay(1, Ct);
            }
            foreach (var (result, key, observed) in requests)
                Assert.True((await result)!.Version >= observed, $"Seed {seed}: {key} returned a value older than an observed change.");
        }
    }

    private static async Task Eventually(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(5, timeout.Token);
    }

    private sealed class LogCapture : ILogger<SnapshotStore<string, TestValue>>
    {
        private readonly ConcurrentQueue<(LogLevel Level, IReadOnlyDictionary<string, object?> State)> _entries = new();
        public IReadOnlyList<(LogLevel Level, IReadOnlyDictionary<string, object?> State)> Entries => [.. _entries];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _entries.Enqueue((logLevel, state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.ToDictionary(x => x.Key, x => x.Value) : new Dictionary<string, object?>()));
    }

    private sealed class ManualTime : TimeProvider
    {
        private long _timestamp = 1;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);
        public void Advance(TimeSpan by) => Interlocked.Add(ref _timestamp, by.Ticks);
    }

    private sealed class MetricCapture : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<(string Name, double Value)> _measurements = [];
        private readonly List<KeyValuePair<string, object?>> _tags = [];
        private readonly string _store;
        public IReadOnlyList<KeyValuePair<string, object?>> Tags { get { lock (_measurements) return _tags.ToArray(); } }

        public MetricCapture(string store)
        {
            _store = store;
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == "Corfedo.Snapshots") listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
            _listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Record(instrument, value, tags));
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
            _listener.Start();
        }

        private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var store = false;
            foreach (var tag in tags)
                store |= tag.Key == "store" && tag.Value as string == _store;
            if (!store) return;
            lock (_measurements)
            {
                foreach (var tag in tags) _tags.Add(tag);
                _measurements.Add((instrument.Name, value));
            }
        }

        public void Observe() => _listener.RecordObservableInstruments();
        public double Sum(string name) { lock (_measurements) return name == "corfedo.snapshots.hits" ? Last(name) : _measurements.Where(x => x.Name == name).Sum(x => x.Value); }
        public double Last(string name) { lock (_measurements) return _measurements.LastOrDefault(x => x.Name == name).Value; }
        public void Dispose() => _listener.Dispose();
    }
}
