using Corfedo.Identity.OAuth.Issuer;

namespace Corfedo.Identity.Tests.Fixtures;

/// <summary>Test-owned synchronization and fault seams around the pipeline's decisive points. Production registers none.</summary>
internal sealed class TestObserver : IOAuthPipelineObserver
{
    public TaskCompletionSource? BeforeLock { get; set; }
    public TaskCompletionSource? ReleaseBeforeLock { get; set; }
    public TaskCompletionSource? AfterLock { get; set; }
    public TaskCompletionSource? ReleaseLock { get; set; }
    public TaskCompletionSource? AtCommit { get; set; }
    public TaskCompletionSource? ReleaseCommit { get; set; }
    public bool AwaitReplayAbort { get; set; }
    public bool FailBeforeCommit { get; set; }
    public bool FailAfterCommit { get; set; }
    // Completes once the server sees the client abort, which it detects after the client has already cancelled.
    public TaskCompletionSource AbortObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool AwaitAbort { get; set; }
    public int Commits { get; private set; }

    public async ValueTask BeforeLockAsync()
    {
        if (BeforeLock is not { } reached) return;
        reached.TrySetResult();
        await ReleaseBeforeLock!.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    public async ValueTask AfterLockAsync()
    {
        if (AfterLock is not { } reached) return;
        reached.TrySetResult();
        await ReleaseLock!.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    public async ValueTask BeforeReplayRevocationAsync(CancellationToken aborted)
    {
        if (AwaitReplayAbort) await WaitForAbortAsync(aborted);
    }

    private async Task WaitForAbortAsync(CancellationToken aborted)
    {
        AtCommit?.TrySetResult();
        try { await Task.Delay(TimeSpan.FromSeconds(10), aborted); throw new TimeoutException("Client abort was not observed."); }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested) { AbortObserved.TrySetResult(); }
    }

    public async ValueTask BeforeCommitAsync(bool success, CancellationToken aborted)
    {
        if (FailBeforeCommit) throw new OAuthWorld.InjectedFailure();
        AtCommit?.TrySetResult();
        if (ReleaseCommit is { } gate) await gate.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (AwaitAbort) await WaitForAbortAsync(aborted);
    }

    public ValueTask AfterCommitAsync()
    {
        Commits++;
        return FailAfterCommit ? throw new OAuthWorld.InjectedFailure() : ValueTask.CompletedTask;
    }
}
