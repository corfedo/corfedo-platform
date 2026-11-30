using Corfedo.Contracts.Configuration;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.System;

namespace Corfedo.Runtime.Changes;

public sealed record ChangeFeedOptions : ISettings
{
    public static string Section => "ChangeFeed";

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan Staleness { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan Retention { get; init; } = TimeSpan.FromHours(1);
    public int MaximumRows { get; init; } = 10000;
    public void Validate()
    {
        if (PollInterval < TimeSpan.FromMilliseconds(50) || PollInterval > TimeSpan.FromSeconds(10) || Staleness < TimeSpan.FromSeconds(1)
            || Staleness > TimeSpan.FromMinutes(5) || Staleness <= PollInterval || Retention < TimeSpan.FromMinutes(10) || Retention > TimeSpan.FromDays(1)
            || MaximumRows is < 100 or > 100000)
            throw new InvalidOperationException("The change feed requires a bounded poll interval, staleness bound above it, retention and row limit.");
    }
}

public sealed record ChangeFeedRow
{
    public required ChangeKind Kind { get; init; }
    public Guid? TenantId { get; init; }
    public string? Key { get; init; }
    public long Revision { get; init; }
}

public sealed record ChangeFeedTick
{
    public required DateTimeOffset DatabaseNow { get; init; }
    public required IReadOnlyList<ChangeFeedRow> Rows { get; init; }
}

/// <summary>
/// Consumers of committed changes of the kinds they declare. Apply runs on the listener loop for a tick with rows of those kinds, receives
/// only those rows, and only schedules work; it never reads the database inline.
/// </summary>
public interface IChangeFeedSubscriber
{
    IReadOnlySet<ChangeKind> Kinds { get; }
    // Replaces all derived state from current rows. Runs at startup and after a feed gap, before rows from the captured lower bound are applied.
    Task ReloadAsync(CancellationToken cancellationToken);
    void Apply(ChangeFeedTick tick);
}

/// <summary>
/// Freshness of the last successful feed read and an estimate of PostgreSQL time. A process that follows the feed is unready until its startup
/// load and while the feed is beyond the staleness bound.
/// </summary>
public sealed class ChangeFeedClock(ChangeFeedOptions options, TimeProvider time) : Hosting.IReadinessContribution
{
    private long _lastSuccess;
    private long _offsetTicks;
    private int _ready;
    private long _appliedThrough = DateTimeOffset.MinValue.UtcTicks;
    public bool IsReady => Volatile.Read(ref _ready) == 1;
    public bool IsFresh => IsReady && time.GetElapsedTime(Volatile.Read(ref _lastSuccess)) < options.Staleness;
    /// <summary>
    /// Database time of the last tick delivered to every subscriber: every change committed before it has been applied or, by subscribers
    /// that load in the background, scheduled.
    /// </summary>
    public DateTimeOffset AppliedThrough => new(Volatile.Read(ref _appliedThrough), TimeSpan.Zero);
    public ValueTask<Hosting.ReadinessResult> ReadAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(IsFresh ? Hosting.ReadinessResult.Ready : new Hosting.ReadinessResult { Unready = true });
    // Session expiry, retention and the Control observation bound compare against this estimate rather than the local clock alone.
    public DateTimeOffset DatabaseNow
    {
        get
        {
            var now = time.GetUtcNow().AddTicks(Volatile.Read(ref _offsetTicks));
            // PostgreSQL timestamps retain microseconds; continuation identities must round-trip at that precision.
            return now.AddTicks(-(now.Ticks % 10));
        }
    }

    public void RequireFresh()
    {
        if (!IsFresh) throw new OperationFailure(FailureCode.Unavailable, "Authority state is not current; retry the operation.");
    }

    internal void Succeeded(DateTimeOffset databaseNow, long started)
    {
        // Measure the offset at the request midpoint so a slow round trip cannot skew it by the whole latency.
        var local = time.GetUtcNow() - time.GetElapsedTime(started) / 2;
        Volatile.Write(ref _offsetTicks, (databaseNow - local).Ticks);
        Volatile.Write(ref _lastSuccess, started);
        Volatile.Write(ref _appliedThrough, databaseNow.UtcTicks);
        Volatile.Write(ref _ready, 1);
    }
}
