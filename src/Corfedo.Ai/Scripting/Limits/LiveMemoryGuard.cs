namespace Corfedo.Ai.Scripting.Limits;

/// <summary>
/// Stops every running script of the process while its live managed heap is above the threshold: the heap the last garbage collection kept,
/// sampled every 100 ms, against <see cref="ScriptingOptions.LiveMemoryPercent"/> of the memory available to the process. Each engine checks
/// the flag between statements through its constraint, so the check costs a field read.
/// </summary>
public sealed class LiveMemoryGuard : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);
    private readonly Func<(long Live, long Available)> _sample;
    private readonly int _percent;
    private readonly Timer _timer;
    private volatile bool _exceeded;

    public LiveMemoryGuard(ScriptingOptions options) : this(options, Heap) { }

    internal LiveMemoryGuard(ScriptingOptions options, Func<(long Live, long Available)> sample)
    {
        _sample = sample;
        _percent = options.LiveMemoryPercent;
        _timer = new Timer(_ => Sample(), null, TimeSpan.Zero, Interval);
    }

    public bool Exceeded => _exceeded;

    internal Jint.Constraint Constraint() => new Stop(this);

    internal void Sample()
    {
        var (live, available) = _sample();
        _exceeded = available > 0 && live > available / 100 * _percent;
    }

    public void Dispose() => _timer.Dispose();

    private static (long, long) Heap()
    {
        var info = GC.GetGCMemoryInfo();
        return (info.HeapSizeBytes - info.FragmentedBytes, info.TotalAvailableMemoryBytes);
    }

    private sealed class Stop(LiveMemoryGuard guard) : Jint.Constraint
    {
        // The check reads a flag without consuming anything, so the interpreter may check it every few statements, also in tight loops.
        public override bool IsAmortizable => true;

        public override void Check()
        {
            if (guard._exceeded) throw new LiveMemoryExceededException();
        }

        public override void Reset() { }
    }
}

/// <summary>A script stopped by the process's live memory guard.</summary>
internal sealed class LiveMemoryExceededException() : Exception("The process's live memory is above the scripts' threshold.");
