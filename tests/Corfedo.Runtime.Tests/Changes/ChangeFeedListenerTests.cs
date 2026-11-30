using System.Diagnostics;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Changes;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Runtime.Tests.Changes;

/// <summary>Real PostgreSQL transactions and Corfedo Work signals; no part of the feed is substituted.</summary>
[Trait("Category", "Integration")]
public sealed class ChangeFeedListenerTests
{
    // With a 10 s poll, sub-poll delivery to both replicas can only come from the signal the commit sends. A rollback reaches neither.
    [Fact]
    public async Task Commit_signals_every_replica_and_rollback_produces_nothing()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var options = new ChangeFeedOptions { PollInterval = TimeSpan.FromSeconds(10), Staleness = TimeSpan.FromSeconds(30) };
        var a = new RecordingSubscriber(); var b = new RecordingSubscriber();
        await using var first = await ChangeFeedReplica.StartAsync(fixture.Database.ConnectionString, options, a);
        await using var second = await ChangeFeedReplica.StartAsync(fixture.Database.ConnectionString, options, b);
        await Record(fixture, "rolled-back", commit: false);
        var started = Stopwatch.GetTimestamp();
        await Record(fixture, "committed", commit: true);
        await Eventual.UntilAsync(() => Task.FromResult(Seen(a, "committed") && Seen(b, "committed")), "signalled replicas", TimeSpan.FromSeconds(5));
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5));
        Assert.False(Seen(a, "rolled-back")); Assert.False(Seen(b, "rolled-back"));
        Assert.Equal(1, await ChangeFeedReplica.CountAsync(fixture.Database.ConnectionString, ChangeKind.Node));
    }

    // A save without a transaction has committed when it returns and signals at once; the 10 s poll cannot deliver it in time.
    [Fact]
    public async Task A_save_without_a_transaction_wakes_the_listener_before_the_poll()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var options = new ChangeFeedOptions { PollInterval = TimeSpan.FromSeconds(10), Staleness = TimeSpan.FromSeconds(30) };
        var seen = new RecordingSubscriber();
        await using var replica = await ChangeFeedReplica.StartAsync(fixture.Database.ConnectionString, options, seen);
        await using var writer = new PostgresSignals(fixture.Database.ConnectionString);
        await using (var db = writer.SystemDb(fixture.Database.ConnectionString))
        {
            ChangeFeed.Record(db, ChangeKind.Node, null, "saved", 1);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        var started = Stopwatch.GetTimestamp();
        await Eventual.UntilAsync(() => Task.FromResult(Seen(seen, "saved")), "signalled save", TimeSpan.FromSeconds(5));
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5));
    }

    // A row inserted without the product context sends no signal; the poll timer still applies it within one interval.
    [Fact]
    public async Task Polling_applies_a_change_whose_signal_was_missed()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var seen = new RecordingSubscriber();
        await using var replica = await ChangeFeedReplica.StartAsync(fixture.Database.ConnectionString, seen);
        await using (var connection = new NpgsqlConnection(fixture.Database.ConnectionString))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var insert = new NpgsqlCommand("INSERT INTO system.change_feed (\"Kind\", \"Key\", \"Revision\") VALUES (8, 'silent', 1)", connection);
            await insert.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        var started = Stopwatch.GetTimestamp();
        await Eventual.UntilAsync(() => Task.FromResult(Seen(seen, "silent")), "polled change", TimeSpan.FromSeconds(5));
        Assert.True(Stopwatch.GetElapsedTime(started) < replica.Options.PollInterval + TimeSpan.FromSeconds(1));
    }

    // The earlier transaction inserts its row last, so its Id is higher than the row committed first. An Id cursor would skip it;
    // the overlapping xmin windows apply visible commits immediately and retain unfinished transactions.
    [Fact]
    public async Task Transactions_committing_out_of_id_order_are_all_applied()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var seen = new RecordingSubscriber();
        await using var replica = await ChangeFeedReplica.StartAsync(fixture.Database.ConnectionString, new ChangeFeedOptions { PollInterval = TimeSpan.FromMilliseconds(100) }, seen);
        await using var early = fixture.SystemDb();
        await using var transaction = await early.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await early.Database.ExecuteSqlRawAsync("SELECT pg_current_xact_id()", cancellationToken: TestContext.Current.CancellationToken);
        await Record(fixture, "late", commit: true);
        await Eventual.UntilAsync(() => Task.FromResult(Seen(seen, "late")), "later commit before older transaction closes");
        ChangeFeed.Record(early, ChangeKind.Node, null, "early", 1);
        await early.SaveChangesAsync(TestContext.Current.CancellationToken);
        await transaction.CommitAsync(TestContext.Current.CancellationToken);
        await Eventual.UntilAsync(() => Task.FromResult(Seen(seen, "early") && Seen(seen, "late")), "both transactions");
        await using var check = fixture.SystemDb();
        var ids = await check.ChangeFeed.Where(x => x.Key == "early" || x.Key == "late").OrderBy(x => x.Id).Select(x => x.Key!).ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "late", "early" }, ids);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        Assert.Single(seen.Rows, row => row.Key == "late");
        Assert.Single(seen.Rows, row => row.Key == "early");
    }

    // A transaction in another database may hold the cluster xmin; visible commits still reach every replica.
    [Fact]
    public async Task Open_older_transaction_does_not_delay_committed_rows_and_clocks_stay_fresh()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var a = new RecordingSubscriber();
        var b = new RecordingSubscriber();
        var options = new ChangeFeedOptions { PollInterval = TimeSpan.FromSeconds(1), Staleness = TimeSpan.FromSeconds(2) };
        await using var first = await ChangeFeedReplica.StartAsync(fixture.Database.ConnectionString, options, a);
        await using var second = await ChangeFeedReplica.StartAsync(fixture.Database.ConnectionString, options, b);
        var otherDatabase = new NpgsqlConnectionStringBuilder(fixture.Database.ConnectionString) { Database = "postgres", Pooling = false };
        await using var older = new NpgsqlConnection(otherDatabase.ConnectionString);
        await older.OpenAsync(TestContext.Current.CancellationToken);
        await using var transaction = await older.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await using (var assign = new NpgsqlCommand("SELECT pg_current_xact_id()", older, transaction))
            await assign.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        await Record(fixture, "committed-behind-open-transaction", commit: true);
        var started = Stopwatch.GetTimestamp();
        await Eventual.UntilAsync(() => Task.FromResult(Seen(a, "committed-behind-open-transaction") && Seen(b, "committed-behind-open-transaction")),
            "delivery while older transaction remains open", options.PollInterval);
        Assert.True(Stopwatch.GetElapsedTime(started) < options.PollInterval);
        Assert.True(first.Clock.IsFresh);
        Assert.True(second.Clock.IsFresh);
        await Task.Delay(TimeSpan.FromMilliseconds(2200), TestContext.Current.CancellationToken);
        Assert.True(first.Clock.IsFresh);
        Assert.True(second.Clock.IsFresh);
        Assert.Single(a.Rows, row => row.Key == "committed-behind-open-transaction");
        Assert.Single(b.Rows, row => row.Key == "committed-behind-open-transaction");
    }

    [Fact]
    public async Task Oversized_overlap_keeps_applying_without_reload_or_loss_of_freshness()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var a = new RecordingSubscriber();
        var b = new RecordingSubscriber();
        var options = new ChangeFeedOptions { PollInterval = TimeSpan.FromMilliseconds(100), Staleness = TimeSpan.FromSeconds(2), MaximumRows = 100 };
        await using var first = await ChangeFeedReplica.StartAsync(fixture.Database.ConnectionString, options, a);
        await using var second = await ChangeFeedReplica.StartAsync(fixture.Database.ConnectionString, options, b);
        await using var older = fixture.SystemDb();
        await using var transaction = await older.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await older.Database.ExecuteSqlRawAsync("SELECT pg_current_xact_id()", cancellationToken: TestContext.Current.CancellationToken);
        await using (var writer = fixture.SystemDb())
        {
            for (var index = 0; index < 101; index++)
                ChangeFeed.Record(writer, ChangeKind.Node, null, $"overlap-{index}", 1);
            await writer.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await Eventual.UntilAsync(() => Task.FromResult(a.Rows.Count >= 202 && b.Rows.Count >= 202), "overlap reapplied without deduplication");
        foreach (var subscriber in new[] { a, b })
        {
            Assert.Equal(1, subscriber.Reloads);
            for (var index = 0; index < 101; index++) Assert.True(Seen(subscriber, $"overlap-{index}"));
        }
        Assert.True(first.Clock.IsFresh);
        Assert.True(second.Clock.IsFresh);
        await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        await Record(fixture, "after-overlap", commit: true);
        await Eventual.UntilAsync(() => Task.FromResult(Seen(a, "after-overlap") && Seen(b, "after-overlap")), "delivery after overlap");
    }

    // Cutting the listener's connection stops successful reads: the clock fails closed after the staleness bound,
    // then recovers without restart and catches up the change committed during the outage.
    [Fact]
    public async Task Unavailable_database_fails_closed_after_the_bound_and_recovers()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        await using var fault = new PostgresTcpFault(fixture.Database.ConnectionString);
        var seen = new RecordingSubscriber();
        var options = new ChangeFeedOptions { PollInterval = TimeSpan.FromMilliseconds(200), Staleness = TimeSpan.FromSeconds(2) };
        await using var replica = await ChangeFeedReplica.StartAsync(fault.ConnectionString, options, seen);
        Assert.True(replica.Clock.IsFresh);
        fault.Cut();
        await Record(fixture, "during-outage", commit: true);
        await Eventual.UntilAsync(() => Task.FromResult(!replica.Clock.IsFresh), "fail closed", TimeSpan.FromSeconds(5));
        Assert.Equal(Corfedo.Contracts.Execution.FailureCode.Unavailable, Assert.Throws<Corfedo.Contracts.Execution.OperationFailure>(replica.Clock.RequireFresh).Code);
        Assert.False(Seen(seen, "during-outage"));
        fault.Restore();
        await Eventual.UntilAsync(() => Task.FromResult(replica.Clock.IsFresh && Seen(seen, "during-outage")), "recovery and catch-up", TimeSpan.FromSeconds(10));
        Assert.Equal(1, seen.Reloads);
    }

    // The tick reports database time; the clock estimate stays within a small margin of PostgreSQL's own clock.
    [Fact]
    public async Task Clock_tracks_database_time()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        await using var replica = await ChangeFeedReplica.StartAsync(fixture.Database.ConnectionString, new RecordingSubscriber());
        await using var db = fixture.SystemDb();
        var now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.True((replica.Clock.DatabaseNow - now).Duration() < TimeSpan.FromSeconds(2));
    }

    // A subscriber receives only ticks with rows of its declared kinds, and only those rows; the clock still advances on every tick.
    [Fact]
    public async Task Subscribers_receive_only_rows_of_their_kinds()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var nodes = new KindSubscriber(ChangeKind.Node); var connections = new KindSubscriber(ChangeKind.ConnectionConfiguration);
        await using var replica = await ChangeFeedReplica.StartAsync(fixture.Database.ConnectionString, nodes, connections);
        await Record(fixture, "only-node", commit: true);
        await using var db = fixture.SystemDb();
        var now = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(TestContext.Current.CancellationToken);
        await Eventual.UntilAsync(() => Task.FromResult(replica.Clock.AppliedThrough >= now), "applied through the commit", TimeSpan.FromSeconds(5));
        var tick = Assert.Single(nodes.Ticks);
        Assert.Equal("only-node", Assert.Single(tick.Rows).Key);
        Assert.Empty(connections.Ticks);
    }

    private sealed class KindSubscriber(ChangeKind kind) : IChangeFeedSubscriber
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<ChangeFeedTick> Ticks = new();
        public IReadOnlySet<ChangeKind> Kinds { get; } = new HashSet<ChangeKind> { kind };
        public Task ReloadAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public void Apply(ChangeFeedTick tick) => Ticks.Enqueue(tick);
    }

    private static bool Seen(RecordingSubscriber subscriber, string key) => subscriber.Rows.Any(x => x.Kind == ChangeKind.Node && x.Key == key);

    // The writer is a process of its own, with its own signals.
    private static async Task Record(IdentityFixture fixture, string key, bool commit)
    {
        await using var writer = new PostgresSignals(fixture.Database.ConnectionString);
        await using var db = writer.SystemDb(fixture.Database.ConnectionString);
        await using var transaction = await db.Database.BeginTransactionAsync();
        ChangeFeed.Record(db, ChangeKind.Node, null, key, 1);
        await db.SaveChangesAsync();
        if (commit) await transaction.CommitAsync(); else await transaction.RollbackAsync();
    }
}
