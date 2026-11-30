namespace Corfedo.Ai.Scripting.Limits;

/// <summary>The scripts this process runs at once, <see cref="ScriptingOptions.Concurrency"/>; a script waits for a slot within its wall time.</summary>
public sealed class ScriptSlots(ScriptingOptions options) : IDisposable
{
    private readonly SemaphoreSlim _slots = new(options.Concurrency);

    /// <summary>A slot to release, or null when none freed up within <paramref name="wait"/>.</summary>
    internal async Task<IDisposable?> EnterAsync(TimeSpan wait, CancellationToken cancellationToken) =>
        await _slots.WaitAsync(wait, cancellationToken) ? new Slot(_slots) : null;

    public void Dispose() => _slots.Dispose();

    private sealed class Slot(SemaphoreSlim slots) : IDisposable
    {
        private int _released;
        public void Dispose() { if (Interlocked.Exchange(ref _released, 1) == 0) slots.Release(); }
    }
}
