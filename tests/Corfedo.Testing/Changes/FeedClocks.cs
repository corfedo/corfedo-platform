using Corfedo.Runtime.Changes;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Testing.Changes;

/// <summary>Change-feed clocks for components tested without a listener.</summary>
public static class FeedClocks
{
    /// <summary>A clock that has just read the feed.</summary>
    public static ChangeFeedClock Fresh(ChangeFeedOptions? options = null, TimeProvider? time = null)
    {
        var clock = new ChangeFeedClock(options ?? new(), time ?? TimeProvider.System);
        Read(clock, time);
        return clock;
    }

    /// <summary>Waits until the process's change-feed listener has read the feed, so its snapshot stores serve requests.</summary>
    public static async Task ReadyAsync(IServiceProvider services)
    {
        var clock = services.GetRequiredService<ChangeFeedClock>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!clock.IsReady) await Task.Delay(20, timeout.Token);
    }

    /// <summary>Records a successful feed read now.</summary>
    public static void Read(ChangeFeedClock clock, TimeProvider? time = null)
    {
        time ??= TimeProvider.System;
        clock.Succeeded(time.GetUtcNow(), time.GetTimestamp());
    }
}
