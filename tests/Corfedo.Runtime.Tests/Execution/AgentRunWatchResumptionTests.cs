using System.Diagnostics;
using System.Runtime.CompilerServices;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;

namespace Corfedo.Runtime.Tests.Execution;

/// <summary>The run-watch resumption helper against a gateway whose opens are scripted; tests that check wait lengths record the waits.</summary>
public sealed class AgentRunWatchResumptionTests
{
    private static readonly Guid Run = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OperationFailure Unreachable => new(FailureCode.Unavailable, "The destination is not reachable.");

    [Fact]
    public async Task An_interruption_after_an_event_reopens_after_that_event()
    {
        var gateway = new ScriptedGateway(
            [Event(1), Event(2), Fail(Unreachable)],
            [Event(3)]);
        var watch = Stopwatch.StartNew();

        var frames = await ReadAsync(gateway, after: null);

        Assert.Equal([1L, 2L, 3L], frames.Select(frame => frame.Event!.Sequence));
        Assert.Equal([null, 2L], gateway.Positions);
        Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(190), $"{watch.Elapsed} before the reopen");
    }

    // A snapshot interrupted after its text began is discarded and sent again whole, at once after a retired channel generation.
    [Fact]
    public async Task An_interruption_inside_a_snapshot_passes_on_no_partial_snapshot()
    {
        var gateway = new ScriptedGateway(
            [Snapshot(5), Text("first "), Fail(new(FailureCode.Unavailable, RemoteStreamEnds.ChannelRenewed))],
            [Snapshot(6), Text("first "), Text("second"), End(6), Event(7)]);
        var time = new RecordedWaits();

        var frames = await ReadAsync(gateway, after: null, time);

        Assert.Equal([WatchAgentRunItemKind.Snapshot, WatchAgentRunItemKind.SnapshotText, WatchAgentRunItemKind.SnapshotText, WatchAgentRunItemKind.SnapshotEnd,
            WatchAgentRunItemKind.Event], frames.Select(frame => frame.Kind));
        Assert.Equal(6, frames[0].Snapshot!.ThroughSequence);
        Assert.Equal("first second", string.Concat(frames.Where(frame => frame.Kind == WatchAgentRunItemKind.SnapshotText).Select(frame => frame.Text!.Text)));
        Assert.Equal([null, null], gateway.Positions);
        Assert.Empty(time.Waits);
    }

    // A reset and its snapshot are one group: interrupted inside it, the stream reopens from the event before the reset.
    [Fact]
    public async Task An_interruption_inside_a_reset_and_its_snapshot_reopens_from_before_the_reset()
    {
        var gateway = new ScriptedGateway(
            [Event(4), Reset(9), Snapshot(9), Fail(new(FailureCode.Unavailable, RemoteStreamEnds.TokenExpired))],
            [Reset(9), Snapshot(9), Text("state"), End(9), Event(10)]);

        var frames = await ReadAsync(gateway, after: 3);

        Assert.Equal([WatchAgentRunItemKind.Event, WatchAgentRunItemKind.Reset, WatchAgentRunItemKind.Snapshot, WatchAgentRunItemKind.SnapshotText,
            WatchAgentRunItemKind.SnapshotEnd, WatchAgentRunItemKind.Event], frames.Select(frame => frame.Kind));
        Assert.Equal([3L, 4L], gateway.Positions);
        Assert.Equal(10, frames[^1].Event!.Sequence);
    }

    [Fact]
    public async Task Heartbeats_pass_on_without_moving_the_position()
    {
        var gateway = new ScriptedGateway(
            [Heartbeat(12), Fail(Unreachable)],
            [Event(8)]);

        var frames = await ReadAsync(gateway, after: 7);

        Assert.Equal([WatchAgentRunItemKind.Heartbeat, WatchAgentRunItemKind.Event], frames.Select(frame => frame.Kind));
        Assert.Equal([7L, 7L], gateway.Positions);
    }

    [Theory]
    [InlineData(FailureCode.Unauthenticated)]
    [InlineData(FailureCode.PermissionDenied)]
    [InlineData(FailureCode.DeadlineExceeded)]
    public async Task Failures_other_than_unavailable_end_the_stream(FailureCode code)
    {
        var gateway = new ScriptedGateway([Event(1), Fail(new(code, "refused"))], [Event(2)]);

        var failure = await Assert.ThrowsAsync<OperationFailure>(() => ReadAsync(gateway, after: null));

        Assert.Equal(code, failure.Code);
        Assert.Single(gateway.Positions);
    }

    // Waits of 250 ms, 500 ms, 1 s and 2 s (±20 %) separate five opens that pass on nothing; the fifth failure ends the stream.
    [Fact]
    public async Task Backoff_doubles_and_the_attempt_limit_ends_an_unreachable_stream()
    {
        var gateway = new ScriptedGateway(Enumerable.Repeat<Step[]>([Fail(Unreachable)], 10).ToArray());
        var time = new RecordedWaits();

        var failure = await Assert.ThrowsAsync<OperationFailure>(() => ReadAsync(gateway, after: null, time));

        Assert.Equal(FailureCode.Unavailable, failure.Code);
        Assert.Equal(AgentRunWatchResumption.MaximumAttempts, gateway.Positions.Count);
        Assert.Collection(time.Waits, [.. new[] { 0.25, 0.5, 1, 2 }.Select(seconds => (Action<TimeSpan>)(wait =>
            Assert.InRange(wait, TimeSpan.FromSeconds(seconds * 0.8), TimeSpan.FromSeconds(seconds * 1.2))))]);
    }

    // A frame passed on resets both the delay and the attempt count.
    [Fact]
    public async Task A_frame_passed_on_resets_the_attempts()
    {
        var unreachable = Enumerable.Repeat<Step[]>([Fail(Unreachable)], AgentRunWatchResumption.MaximumAttempts - 1);
        var gateway = new ScriptedGateway([.. unreachable, [Event(1), Fail(Unreachable)], .. unreachable, [Event(2)]]);

        var frames = await ReadAsync(gateway, after: null);

        Assert.Equal([1L, 2L], frames.Select(frame => frame.Event!.Sequence));
        Assert.Equal(2 * AgentRunWatchResumption.MaximumAttempts, gateway.Positions.Count);
    }

    [Fact]
    public async Task The_callers_cancellation_ends_a_backoff_wait()
    {
        var gateway = new ScriptedGateway(Enumerable.Repeat<Step[]>([Fail(Unreachable)], 10).ToArray());
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancellation.CancelAfter(TimeSpan.FromMilliseconds(100));
        var watch = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in AgentRunWatchResumption.FollowAsync(gateway, Request(null), Authority(TimeSpan.FromMinutes(1)), TimeProvider.System,
                cancellation.Token)) { }
        });

        Assert.Single(gateway.Positions);
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(190), $"{watch.Elapsed} until the wait ended");
    }

    // Inside the channel stream, the admitted deadline and a failed credential revalidation end a backoff wait.
    [Fact]
    public async Task The_stream_deadline_ends_a_backoff_wait()
    {
        var gateway = new ScriptedGateway(Enumerable.Repeat<Step[]>([Fail(Unreachable)], 10).ToArray());
        var watch = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<Exception>(() => ChannelAsync(gateway, Authority(TimeSpan.FromMilliseconds(600)), new(), _ => Task.FromResult(true)));

        Assert.InRange(gateway.Positions.Count, 2, 3);
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(1100), $"{watch.Elapsed} until the stream ended");
    }

    [Fact]
    public async Task A_failed_channel_revalidation_ends_a_backoff_wait()
    {
        var gateway = new ScriptedGateway(Enumerable.Repeat<Step[]>([Fail(Unreachable)], 10).ToArray());
        var limits = new InvocationLifetimeOptions { StreamRevalidationCadence = TimeSpan.FromMilliseconds(600) };

        var failure = await Assert.ThrowsAsync<OperationFailure>(() =>
            ChannelAsync(gateway, Authority(TimeSpan.FromMinutes(1)), limits, _ => Task.FromResult(false)));

        Assert.Equal(FailureCode.Unauthenticated, failure.Code);
        Assert.InRange(gateway.Positions.Count, 2, 3);
    }

    private static async Task<List<WatchAgentRunItem>> ReadAsync(ScriptedGateway gateway, long? after, TimeProvider? time = null)
    {
        var frames = new List<WatchAgentRunItem>();
        await foreach (var frame in AgentRunWatchResumption.FollowAsync(gateway, Request(after), Authority(TimeSpan.FromMinutes(1)), time ?? TimeProvider.System, Ct))
            frames.Add(frame);
        return frames;
    }

    /// <summary>Records each requested wait and ends it at once, so wait lengths are checked without measuring elapsed time.</summary>
    private sealed class RecordedWaits : TimeProvider
    {
        private readonly List<TimeSpan> _waits = [];
        public TimeSpan[] Waits { get { lock (_waits) return [.. _waits]; } }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_waits) _waits.Add(dueTime);
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new Ended();
        }
        private sealed class Ended : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static async Task ChannelAsync(ScriptedGateway gateway, InvocationAuthority authority, InvocationLifetimeOptions limits,
        Func<CancellationToken, Task<bool>> revalidate)
    {
        await foreach (var _ in ChannelStream.RunAsync(authority, limits, TimeProvider.System,
            stop => AgentRunWatchResumption.FollowAsync(gateway, Request(null), authority, TimeProvider.System, stop), revalidate, Ct)) { }
    }

    private static WatchAgentRunRequest Request(long? after) => new() { RunId = Run, AfterSequence = after };

    private static InvocationAuthority Authority(TimeSpan validFor) => new()
    {
        Selection = ResourceSelection.All, ContinuityId = Guid.NewGuid(), Permissions = DelegatedPermissions.ActiveAll,
        ValidUntil = DateTimeOffset.UtcNow + validFor, ActorId = Guid.NewGuid(), TenantId = Guid.NewGuid(),
        Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Browser, Origin = InvocationChannel.Browser }
    };

    private static Step Event(long sequence) => new(new()
    {
        Kind = WatchAgentRunItemKind.Event,
        Event = new() { Sequence = sequence, ExecutionVersion = 1, Kind = "test", Payload = "{}" }
    });

    private static Step Snapshot(long through) => new(new()
    {
        Kind = WatchAgentRunItemKind.Snapshot,
        Snapshot = new() { ThroughSequence = through, Status = AiRunStatus.Running, RootAgentInstanceId = Run, CompletedStepNumber = 0 }
    });

    private static Step Text(string text) => new(new() { Kind = WatchAgentRunItemKind.SnapshotText, Text = new() { StepNumber = 1, Text = text } });
    private static Step End(long through) => new(new() { Kind = WatchAgentRunItemKind.SnapshotEnd, ThroughSequence = through });
    private static Step Reset(long through) => new(new()
        { Kind = WatchAgentRunItemKind.Reset, ThroughSequence = through, ResetReason = AgentRunResetReason.TooFarBehind });
    private static Step Heartbeat(long committed) => new(new() { Kind = WatchAgentRunItemKind.Heartbeat, LastCommittedSequence = committed });
    private static Step Fail(OperationFailure failure) => new(null, failure);

    private sealed record Step(WatchAgentRunItem? Frame, OperationFailure? Failure = null);

    /// <summary>Answers each open of the watch with the next script and records the position it was opened from.</summary>
    private sealed class ScriptedGateway(params Step[][] opens) : IGateway
    {
        private int _next;

        public List<long?> Positions { get; } = [];

        public ValueTask<T> InvokeAsync<T>(IOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public IAsyncEnumerable<T> StreamAsync<T>(IStreamOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default)
        {
            Positions.Add(((WatchAgentRunRequest)(object)operation).AfterSequence);
            return (IAsyncEnumerable<T>)Play(opens[_next++], cancellationToken);
        }

        private static async IAsyncEnumerable<WatchAgentRunItem> Play(Step[] steps, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var step in steps)
            {
                await Task.Yield();
                cancellationToken.ThrowIfCancellationRequested();
                if (step.Failure is not null) throw step.Failure;
                yield return step.Frame!;
            }
        }
    }
}
