using Corfedo.Runtime.Configuration;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Sources.Forge.Composition;

/// <summary>
/// The forge adapters with their operation limits (<c>Sources:Forge:Execution</c>) and synchronization limits (<c>Sources:Forge:Sync</c>):
/// the Gateway's connection and discovery operations, Control's build claims and the Worker's pull synchronization.
/// </summary>
public sealed class ForgeAdapters : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Settings<ForgeExecutionOptions>();
        component.Settings<ForgeSyncOptions>();
        component.Services(services =>
        {
            services.AddSingleton(new ForgeOrigins());
            services.AddTransient<GitHubForgeClient>();
            services.AddTransient<IForgeAdapter, GitHubAppAdapter>().AddTransient<IForgeAdapter, GitHubTokenAdapter>()
                .AddTransient<IForgeAdapter, GitLabTokenAdapter>().AddTransient<IForgeAdapter, GiteaTokenAdapter>()
                .AddTransient<IForgeAdapter, BitbucketCloudTokenAdapter>().AddTransient<IForgeAdapter, AzureDevOpsTokenAdapter>().AddTransient<IForgeAdapter, GerritTokenAdapter>()
                .AddTransient<Forge.ForgeAdapters>();
            // GitHub closes idle HTTP/1.1 connections after about 30 seconds without a Keep-Alive hint, and a request racing that close
            // fails without a retry when it has a body (installation tokens). Idle connections are scavenged every quarter of the idle
            // timeout, so 20 seconds keeps reuse below 25 seconds.
            services.AddHttpClient<ForgeHttp>(client => client.Timeout = Timeout.InfiniteTimeSpan)
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false,
                    ConnectTimeout = TimeSpan.FromSeconds(10), PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                    PooledConnectionIdleTimeout = TimeSpan.FromSeconds(20), MaxResponseHeadersLength = 32 });
        });
    }
}
