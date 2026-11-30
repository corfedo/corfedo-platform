using System.Text;
using System.Threading.Channels;
using Corfedo.Ai.Execution.Leases;
using Corfedo.Runtime.Execution;

namespace Corfedo.Ai.Execution.Writing;

/// <summary>
/// The one ordered writer of an executing instance. It applies the loop's writes in order as short fenced transactions. Text deltas
/// coalesce for the configured flush interval after the first unflushed one or up to the configured size, and flush immediately before
/// any other write; writes that arrive while a transaction is in flight join the next one. The queue is bounded, so the loop waits when it
/// is full. A fenced write that finds the instance lost or its run stopped reports the result and stops the writer; that or any other
/// failure fails every later write and flush.
/// </summary>
internal sealed class AgentWriter : IAsyncDisposable
{
    private abstract record Item;
    private sealed record Write : Item { public required AgentWrite Value { get; init; } }
    private sealed record Barrier : Item { public required TaskCompletionSource Done { get; init; } }

    // Consecutive text deltas of one step accumulate here before they become one write.
    private sealed class TextRun
    {
        public required int StepNumber { get; init; }
        public StringBuilder Text { get; } = new();
    }

    private readonly OperationInvoker invoker;
    private readonly AgentFence fence;
    private readonly AgentExecutionOptions options;
    private readonly TimeProvider time;
    private readonly Action<AgentWriteResult> stopped;
    private readonly Channel<Item> queue;
    private readonly CancellationTokenSource disposal = new();
    private readonly Task loop;

    public AgentWriter(OperationInvoker invoker, AgentFence fence, AgentExecutionOptions options, TimeProvider time, Action<AgentWriteResult> stopped)
    {
        (this.invoker, this.fence, this.options, this.time, this.stopped) = (invoker, fence, options, time, stopped);
        queue = Channel.CreateBounded<Item>(new BoundedChannelOptions(options.WriterQueueLength) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
        loop = Task.Run(RunAsync);
    }

    public ValueTask WriteAsync(AgentWrite write, CancellationToken cancellationToken) => queue.Writer.WriteAsync(new Write { Value = write }, cancellationToken);

    /// <summary>Waits until every earlier write is committed.</summary>
    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await queue.Writer.WriteAsync(new Barrier { Done = done }, cancellationToken);
        await done.Task.WaitAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        queue.Writer.TryComplete();
        await disposal.CancelAsync();
        // A failure already reached the loop through its writes and flushes.
        try { await loop; } catch (Exception) { }
        disposal.Dispose();
    }

    private async Task RunAsync()
    {
        var reader = queue.Reader;
        List<object> pending = [];
        List<TaskCompletionSource> barriers = [];
        var textBytes = 0;
        // Cancelled at the flush interval after the first unflushed delta, or on disposal.
        CancellationTokenSource? flushTimer = null;
        CancellationTokenSource? flushWait = null;
        try
        {
            while (true)
            {
                Item? item = null;
                var timedOut = false;
                if (flushWait is not null)
                {
                    try { if (!await reader.WaitToReadAsync(flushWait.Token)) timedOut = true; }
                    catch (OperationCanceledException) when (!disposal.IsCancellationRequested) { timedOut = true; }
                    if (!timedOut) reader.TryRead(out item);
                }
                else if (!await reader.WaitToReadAsync(disposal.Token)) return;
                else reader.TryRead(out item);

                var commit = timedOut;
                if (item is not null) commit |= Add(item);
                if (commit)
                {
                    // Writes that arrived meanwhile join this transaction.
                    while (reader.TryRead(out var next)) Add(next);
                    if (pending.Count > 0)
                    {
                        var writes = pending.Select(x => x is TextRun run ? new AgentTextWrite { StepNumber = run.StepNumber, Text = run.Text.ToString() } : (AgentWrite)x).ToArray();
                        pending.Clear();
                        textBytes = 0;
                        ResetFlushTimer();
                        var result = await invoker.InvokeSystemAsync(new CommitAgentWrites { Fence = fence, Writes = writes }, disposal.Token);
                        if (result != AgentWriteResult.Committed)
                        {
                            // The loop is cancelled before its writes fail, so it treats them as the stop they are.
                            stopped(result);
                            Fail(barriers, new AgentWriterStoppedException(result));
                            return;
                        }
                    }
                    foreach (var barrier in barriers) barrier.TrySetResult();
                    barriers.Clear();
                }
            }
        }
        catch (OperationCanceledException) when (disposal.IsCancellationRequested) { Fail(barriers, new OperationCanceledException(disposal.Token)); }
        catch (Exception error)
        {
            Fail(barriers, error);
            throw;
        }
        finally { ResetFlushTimer(); }

        void ResetFlushTimer()
        {
            flushWait?.Dispose();
            flushTimer?.Dispose();
            (flushWait, flushTimer) = (null, null);
        }

        // Returns whether the batch must commit now.
        bool Add(Item item)
        {
            switch (item)
            {
                case Barrier barrier:
                    barriers.Add(barrier.Done);
                    return true;
                case Write { Value: AgentTextWrite text }:
                    if (pending.Count == 0 || pending[^1] is not TextRun run || run.StepNumber != text.StepNumber)
                        pending.Add(run = new TextRun { StepNumber = text.StepNumber });
                    run.Text.Append(text.Text);
                    textBytes += Encoding.UTF8.GetByteCount(text.Text);
                    if (flushTimer is null)
                    {
                        flushTimer = new CancellationTokenSource(options.DeltaFlush, time);
                        flushWait = CancellationTokenSource.CreateLinkedTokenSource(flushTimer.Token, disposal.Token);
                    }
                    return textBytes >= options.DeltaFlushBytes;
                case Write write:
                    pending.Add(write.Value);
                    return true;
                default: throw new InvalidOperationException($"Unknown writer item {item.GetType().Name}.");
            }
        }
    }

    private void Fail(List<TaskCompletionSource> barriers, Exception error)
    {
        queue.Writer.TryComplete(error);
        foreach (var barrier in barriers) barrier.TrySetException(error);
        // Barriers still queued fail as well.
        while (queue.Reader.TryRead(out var item))
            if (item is Barrier barrier) barrier.Done.TrySetException(error);
    }
}

/// <summary>The writer stopped because a fenced write found the instance lost or its run stopped.</summary>
internal sealed class AgentWriterStoppedException(AgentWriteResult result) : Exception($"The agent writer stopped: {result}.")
{
    public AgentWriteResult Result { get; } = result;
}
