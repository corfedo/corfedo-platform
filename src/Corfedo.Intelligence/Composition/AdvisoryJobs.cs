using System.Net;
using Corfedo.Intelligence.Advisories;
using Corfedo.Runtime.Configuration;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling;
using Corfedo.Runtime.Scheduling.Composition;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Intelligence.Composition;

/// <summary>The Worker's OSV advisory import (<c>Intelligence:Advisories</c>): the export client, the dispatcher and the per-feed sync
/// jobs.</summary>
public sealed class AdvisoryJobs : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<WorkerScheduling>().Requires<ProductDatabase>();
        component.Settings<OsvSyncOptions>();
        component.Services(services =>
        {
            services.AddSingleton(new AdvisorySyncLimits());
            services.AddHttpClient<OsvExportClient>(client => client.Timeout = Timeout.InfiniteTimeSpan)
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None,
                    ConnectTimeout = TimeSpan.FromSeconds(10), PooledConnectionLifetime = TimeSpan.FromMinutes(5), MaxConnectionsPerServer = 16
                });
        });
        component.Contribute<PlatformWork>(work => work
            .AddPeriodicJob<SyncOsvAdvisories, OsvSyncExecutor>(AdvisorySync.Definition, TimeSpan.FromHours(1), job => job
                .Lease(TimeSpan.FromMinutes(5)))
            .AddJob<SyncOsvFeed, OsvFeedExecutor>(AdvisorySync.FeedDefinition, job => job
                .Capacity(2).Lease(TimeSpan.FromMinutes(10))));
    }
}
