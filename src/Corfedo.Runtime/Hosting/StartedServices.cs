using Microsoft.Extensions.Hosting;

namespace Corfedo.Runtime.Hosting;

/// <summary>
/// A background service whose work begins once every hosted service has started, so its first pass finds Corfedo Work accepting
/// requests. The host watches <see cref="RunAsync"/> as it watches any background service: a failure is logged and stops the host.
/// When the host stops, or fails to start, before it has started, <see cref="RunAsync"/> never runs.
/// </summary>
public abstract class StartedBackgroundService : BackgroundService, IHostedLifecycleService
{
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The service's work, from the host's start until <paramref name="stoppingToken"/> is cancelled.</summary>
    protected abstract Task RunAsync(CancellationToken stoppingToken);

    protected sealed override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _started.Task.WaitAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        await RunAsync(stoppingToken);
    }

    Task IHostedLifecycleService.StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    Task IHostedLifecycleService.StartedAsync(CancellationToken cancellationToken)
    {
        _started.TrySetResult();
        return Task.CompletedTask;
    }

    Task IHostedLifecycleService.StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    Task IHostedLifecycleService.StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// One-time work that runs once every hosted service has started, so it can invoke operations and publish. The host's start waits for it,
/// and a failure fails the start.
/// </summary>
public abstract class StartedTask : IHostedLifecycleService
{
    /// <summary>The work; the host calls it once, after every hosted service has started.</summary>
    protected abstract Task RunAsync(CancellationToken cancellationToken);

    public Task StartedAsync(CancellationToken cancellationToken) => RunAsync(cancellationToken);

    Task IHostedLifecycleService.StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    Task IHostedService.StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    Task IHostedLifecycleService.StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    Task IHostedService.StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    Task IHostedLifecycleService.StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
