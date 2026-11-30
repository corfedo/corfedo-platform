using System.Net;
using Corfedo.Intelligence.Weaknesses;
using Corfedo.Runtime.Configuration;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling;
using Corfedo.Runtime.Scheduling.Composition;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Intelligence.Composition;

/// <summary>The Worker's CWE list import (<c>Intelligence:Weaknesses</c>): the catalogue client and the daily sync job.</summary>
public sealed class WeaknessJobs : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<WorkerScheduling>().Requires<ProductDatabase>();
        component.Settings<CweSyncOptions>();
        component.Services(services => services.AddHttpClient<CweCatalogueClient>(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None,
                ConnectTimeout = TimeSpan.FromSeconds(10), PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            }));
        component.Contribute<PlatformWork>(work => work
            .AddPeriodicJob<SyncWeaknessCatalogue, CweSyncExecutor>(WeaknessSync.Definition, TimeSpan.FromHours(24), job => job
                .Lease(TimeSpan.FromMinutes(5))));
    }
}
