using Corfedo.Features.Indexing.Artifacts;

namespace Corfedo.Features.Tests.Indexing.Artifacts;

[Trait("Category", "Unit")]
public sealed class ArtifactProgressTests
{
    // A stalled read cancels after the 60-second idle budget; regular byte progress survives a longer total read.
    [Fact]
    public async Task Sixty_second_stall_budget_cancels_while_byte_progress_can_exceed_total_duration()
    {
        var time = new ManualTimers();
        using var stalled = new ArtifactProgressBudget(CancellationToken.None, time);
        using var progressing = new ArtifactProgressBudget(CancellationToken.None, time);
        using var stallStream = new ArtifactProgressStream(new StorageStream(stall: true), stalled);
        using var progressStream = new ArtifactProgressStream(new StorageStream(stall: false), progressing);
        var stall = stallStream.ReadExactlyAsync(new byte[1], stalled.Token).AsTask();
        await ProgressAsync(); await ProgressAsync();
        time.Advance(TimeSpan.FromSeconds(19));
        Assert.False(stall.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stall);
        await ProgressAsync(); await ProgressAsync();
        Assert.False(progressing.Token.IsCancellationRequested);
        Assert.ThrowsAny<OperationCanceledException>(() => stallStream.Read(new byte[1], 0, 1));

        // Each read after 20 seconds makes byte progress, so the budget never sees 60 idle seconds.
        async Task ProgressAsync()
        {
            time.Advance(TimeSpan.FromSeconds(20));
            Assert.Equal(1, await progressStream.ReadAsync(new byte[1], progressing.Token));
        }
    }

    // Cancelling the operation cancels its budget at once.
    [Fact]
    public void Outer_cancellation_cancels_the_budget()
    {
        using var outer = new CancellationTokenSource();
        using var budget = new ArtifactProgressBudget(outer.Token, new ManualTimers());
        outer.Cancel();
        Assert.True(budget.Token.IsCancellationRequested);
    }

    private sealed class StorageStream(bool stall) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 1;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (stall) await Task.Delay(Timeout.Infinite, cancellationToken);
            buffer.Span[0] = 1; return 1;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>One-shot timers that fire only when the test advances time.</summary>
    private sealed class ManualTimers : TimeProvider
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
}
