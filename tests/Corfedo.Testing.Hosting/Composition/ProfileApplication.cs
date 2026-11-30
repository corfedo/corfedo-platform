using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Testing.Hosting.Composition;

/// <summary>A composed profile host and the files it reads, which are deleted when the host is disposed.</summary>
public sealed class ProfileApplication(WebApplication app, ProfileFiles files) : IHost, IAsyncDisposable
{
    public WebApplication App { get; } = app;
    public ProfileFiles Files { get; } = files;
    public IServiceProvider Services => App.Services;

    private bool _running;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        // A hosted service that fails to resolve fails here, before the host starts: the host cannot stop when its services never resolved.
        _ = App.Services.GetServices<IHostedService>();
        _running = true;
        await App.StartAsync(cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (!_running) return;
        _running = false;
        await App.StopAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await StopAsync(timeout.Token); }
        finally
        {
            await App.DisposeAsync();
            Files.Dispose();
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
