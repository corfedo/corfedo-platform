using Corfedo.Runtime.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Runtime.Tests.Hosting;

[Trait("Category", "Unit")]
public sealed class StartedServicesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task A_started_background_service_runs_once_every_hosted_service_has_started()
    {
        var later = new SlowStart();
        var loop = new Loop(later);
        using var host = Build(services => services.AddHostedService(_ => loop).AddHostedService(_ => later));
        await host.StartAsync(Ct);
        Assert.True(await loop.Entered.Task.WaitAsync(Wait, Ct));
        await host.StopAsync(Ct);
        Assert.True(loop.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task A_started_background_service_failure_stops_the_host()
    {
        var loop = new Loop(null) { Failure = new InvalidOperationException("loop failed") };
        using var host = Build(services => services.AddHostedService(_ => loop));
        var stopping = new TaskCompletionSource();
        host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(stopping.SetResult);
        await host.StartAsync(Ct);
        await stopping.Task.WaitAsync(Wait, Ct);
        await host.StopAsync(Ct);
    }

    [Fact]
    public async Task A_started_background_service_does_not_run_when_the_host_fails_to_start()
    {
        var loop = new Loop(null);
        using var host = Build(services => services.AddHostedService(_ => loop).AddHostedService(_ => new FailingStart()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(Ct));
        await host.StopAsync(Ct);
        // BackgroundService starts ExecuteAsync through Task.Run with the stopping token; a stop that comes first cancels that task before it runs.
        Assert.True(loop.ExecuteTask!.Status is TaskStatus.RanToCompletion or TaskStatus.Canceled, $"ExecuteTask {loop.ExecuteTask.Status}");
        Assert.False(loop.Entered.Task.IsCompleted);
    }

    [Fact]
    public async Task A_started_task_runs_once_every_hosted_service_has_started_and_its_failure_fails_the_start()
    {
        var later = new SlowStart();
        var task = new OneTime(later);
        using (var host = Build(services => services.AddHostedService(_ => task).AddHostedService(_ => later)))
        {
            await host.StartAsync(Ct);
            Assert.Equal([true], task.Runs);
            await host.StopAsync(Ct);
        }

        using var failing = Build(services => services.AddHostedService(_ => new OneTime(null) { Failure = new InvalidOperationException("task failed") }));
        Assert.Equal("task failed", (await Assert.ThrowsAsync<InvalidOperationException>(() => failing.StartAsync(Ct))).Message);
    }

    private static IHost Build(Action<IServiceCollection> register)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        register(builder.Services);
        return builder.Build();
    }

    // Started after the service under test; its start gives a service that does not wait for the host a chance to run first.
    private sealed class SlowStart : IHostedService
    {
        public volatile bool Started;

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200), cancellationToken);
            Started = true;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FailingStart : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("start failed");
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Loop(SlowStart? later) : StartedBackgroundService
    {
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Exception? Failure { get; init; }

        protected override async Task RunAsync(CancellationToken stoppingToken)
        {
            Entered.SetResult(later?.Started ?? true);
            if (Failure is not null) throw Failure;
            await Task.Delay(Timeout.Infinite, stoppingToken).ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }

    private sealed class OneTime(SlowStart? later) : StartedTask
    {
        public List<bool> Runs { get; } = [];
        public Exception? Failure { get; init; }

        protected override Task RunAsync(CancellationToken cancellationToken)
        {
            if (Failure is not null) throw Failure;
            Runs.Add(later?.Started ?? true);
            return Task.CompletedTask;
        }
    }
}
