using System.Threading.Channels;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Hosting;

namespace Corfedo.Features.Search.History;

/// <summary>
/// The process's read events between their publication and their recording. The queue itself is unbounded; the publisher's byte budget
/// (<see cref="GatewayReadCompletedPublisher"/>) bounds what it holds.
/// </summary>
public sealed class GatewayReadCompletedQueue
{
    private readonly Channel<GatewayReadCompleted> _channel = Channel.CreateUnbounded<GatewayReadCompleted>(new() { SingleReader = true });

    /// <summary>Queues an event; false once the queue no longer accepts events.</summary>
    public bool TryWrite(GatewayReadCompleted message) => _channel.Writer.TryWrite(message);
    public ChannelReader<GatewayReadCompleted> Reader => _channel.Reader;
    /// <summary>Accepts no more events; later publications are dropped.</summary>
    public void Complete() => _channel.Writer.TryComplete();
}

/// <summary>
/// Records the queued read events one batch at a time: up to <see cref="BatchSize"/> events, collected for at most <see cref="BatchWindow"/>
/// after the first. A batch that fails or outlasts <see cref="BatchTimeout"/> is dropped and counted, and every event's reservation is
/// released once its batch ended. Events still queued when the process stops are not recorded.
/// </summary>
public sealed class GatewayReadCompletedRecorder(GatewayReadCompletedQueue queue, OperationInvoker destination, GatewayReadCompletedPublisher publisher)
    : StartedBackgroundService
{
    public const int BatchSize = 32;
    public static readonly TimeSpan BatchWindow = TimeSpan.FromMilliseconds(100);
    public static readonly TimeSpan BatchTimeout = TimeSpan.FromSeconds(5);

    protected override async Task RunAsync(CancellationToken stoppingToken)
    {
        var batch = new List<GatewayReadCompleted>(BatchSize);
        try
        {
            while (await queue.Reader.WaitToReadAsync(stoppingToken))
            {
                await CollectAsync(batch, stoppingToken);
                await RecordAsync([.. batch], destination, publisher, stoppingToken);
                batch.Clear();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            foreach (var message in batch) message.Retention?.Dispose();
        }
    }

    /// <summary>Records one batch through the system operation, counting a failure instead of throwing, and releases its reservations.</summary>
    public static async Task RecordAsync(GatewayReadCompleted[] events, OperationInvoker destination, GatewayReadCompletedPublisher publisher,
        CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(BatchTimeout);
            await destination.InvokeSystemAsync(new RecordGatewayReadCompleted { Events = events }, cancellationToken: timeout.Token);
        }
        catch (Exception error)
        {
            publisher.BatchFailed(error);
        }
        finally
        {
            foreach (var message in events) message.Retention?.Dispose();
        }
    }

    private async Task CollectAsync(List<GatewayReadCompleted> batch, CancellationToken stoppingToken)
    {
        Take(batch);
        if (batch.Count == BatchSize) return;
        using var window = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        window.CancelAfter(BatchWindow);
        try
        {
            while (batch.Count < BatchSize && await queue.Reader.WaitToReadAsync(window.Token)) Take(batch);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }
    }

    private void Take(List<GatewayReadCompleted> batch)
    {
        while (batch.Count < BatchSize && queue.Reader.TryRead(out var message)) batch.Add(message);
    }
}
