namespace Corfedo.Testing.Time;

/// <summary>One-shot timers that fire only when the test advances time.</summary>
public sealed class ManualTimers : TimeProvider
{
    private readonly List<Timer> _timers = [];
    private TimeSpan _now;
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback, state);
        lock (_timers) _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }
    public void Advance(TimeSpan delta)
    {
        _now += delta;
        Timer[] due;
        lock (_timers) due = _timers.Where(timer => timer.Due <= _now).ToArray();
        foreach (var timer in due) timer.Fire();
    }
    private sealed class Timer(ManualTimers owner, TimerCallback callback, object? state) : ITimer
    {
        public TimeSpan Due { get; private set; } = TimeSpan.MaxValue;
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Due = dueTime == Timeout.InfiniteTimeSpan ? TimeSpan.MaxValue : owner._now + dueTime;
            return true;
        }
        public void Fire() { Due = TimeSpan.MaxValue; callback(state); }
        public void Dispose() { lock (owner._timers) owner._timers.Remove(this); }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
