using Corfedo.Features.Indexing.Composition;
using Corfedo.Features.Repositories.Composition;
using Corfedo.Features.Sources.Forge.Composition;
using Corfedo.Features.Sources.Sync;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling;
using Corfedo.Runtime.Scheduling.Composition;
using Corfedo.Runtime.Security.Composition;
using Corfedo.Troupe;

namespace Corfedo.Features.Sources.Composition;

/// <summary>
/// The Worker's forge synchronization over the forge adapters and their stored credentials: the dispatcher requests the job of each budget
/// scope with runnable work, and waits complete the scope's job instead of retrying it. Change checks compare builds with the workspace
/// build inputs under the build input limits, and with the output revision builds target (<c>Indexing:Builds</c>).
/// </summary>
public sealed class SourceJobs : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<WorkerScheduling>().Requires<RepositorySettings>().Requires<IndexingSettings>().Requires<ForgeAdapters>()
            .Requires<ProductDatabase>().Requires<ProductSecrets>()
            .Requires<OperationInvocation>().Requires<DurableEvents>();
        component.Contribute<PlatformWork>(work => work
            .AddPeriodicJob<DispatchForgeSync, ForgeSyncDispatchExecutor>(ForgeSync.DispatchDefinition, ForgeSync.DispatchInterval, job => job
                .Lease(TimeSpan.FromMinutes(2)))
            .AddJob<SynchronizeForgeScope, ForgeSyncScopeExecutor>(ForgeSync.Definition, job => job
                .Capacity(8).Lease(TimeSpan.FromMinutes(5))));
    }
}
