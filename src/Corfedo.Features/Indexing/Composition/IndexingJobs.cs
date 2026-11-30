using Corfedo.Features.Indexing.CachePurges;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling;
using Corfedo.Runtime.Scheduling.Composition;
using Corfedo.Troupe;

namespace Corfedo.Features.Indexing.Composition;

/// <summary>The Worker's indexing jobs: retention of the cache purge feed (<c>Indexing:Builds:CachePurgeRetention</c>).</summary>
public sealed class IndexingJobs : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<WorkerScheduling>().Requires<ProductDatabase>().Requires<IndexingSettings>();
        component.Contribute<PlatformWork>(work => work
            .AddPeriodicJob<RetainCachePurges, CachePurgeRetentionExecutor>(CachePurgeRetention.Definition, TimeSpan.FromHours(1), job => job
                .Lease(TimeSpan.FromMinutes(5))));
    }
}
