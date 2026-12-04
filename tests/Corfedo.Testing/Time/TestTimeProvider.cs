namespace Corfedo.Testing.Time;

/// <summary>Controls business time per fixture. Monotonic time and timers still synchronize real network/background work.
/// Unit tests that control timers and elapsed time as well use <c>FakeTimeProvider</c>.</summary>
public sealed class TestTimeProvider : TimeProvider
{
    private long _utcTicks;
    public TestTimeProvider(DateTimeOffset? now = null) => _utcTicks = (now ?? DateTimeOffset.UtcNow).UtcTicks;
    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);
    public void Advance(TimeSpan delta) => Interlocked.Add(ref _utcTicks, delta.Ticks);
}
