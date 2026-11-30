using Corfedo.Contracts.Configuration;

namespace Corfedo.Ai.Journal;

/// <summary>Bounds of run watch readers and the retention of streamed text.</summary>
public sealed record RunJournalOptions : ISettings
{
    public static string Section => "Ai:Journal";

    /// <summary>Events a reader fetches at once, when its consumer has taken the previous page.</summary>
    public int PageSize { get; init; } = 500;
    /// <summary>A page also ends once its stored payloads reach this many bytes, so a page of long text events stays small.</summary>
    public int PageBytes { get; init; } = 1024 * 1024;
    /// <summary>A cursor further behind the last committed sequence receives a reset with a snapshot instead of a replay.</summary>
    public int MaximumBehind { get; init; } = 2_000;
    /// <summary>A waiting reader checks the run this often, whether or not a notification arrived.</summary>
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan Heartbeat { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>Text delta events are purged this long after their run ended; the snapshot then carries the committed text.</summary>
    public TimeSpan TextDeltaRetention { get; init; } = TimeSpan.FromDays(7);

    public void Validate()
    {
        if (PageSize is < 1 or > 500 || PageBytes < 1 || MaximumBehind < PageSize || Poll < TimeSpan.FromMilliseconds(10) || Poll > TimeSpan.FromSeconds(2)
            || Heartbeat < TimeSpan.FromSeconds(1) || Heartbeat > TimeSpan.FromSeconds(15) || TextDeltaRetention < TimeSpan.FromDays(1))
            throw new InvalidOperationException(
                "Run journal pages hold 1–500 events within the replay window, readers poll at least every 2 s with heartbeats at least every 15 s, and retention is at least a day.");
    }
}
