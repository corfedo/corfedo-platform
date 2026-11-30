using Corfedo.Data.Entities.Indexing;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Features.Indexing.Recovery;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling;
using Corfedo.Troupe;
using Corfedo.Work;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Indexing.Composition;

/// <summary>
/// Control's indexing loops: completion validation, for which this process registers the
/// validation lease source (<see cref="CompletionValidationSource"/>) with <see cref="CompletionValidationHandler"/>; and the rebuild reconciler
/// (<see cref="InputRebuilds"/>) and the artifact storage sweep (<see cref="ArtifactStorageSweep"/>), each once per interval across Control's
/// replicas on Corfedo Work.
/// </summary>
public sealed class IndexingRecovery : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<ControlIndexing>().Requires<OperationInvocation>().Requires<DurableWork>();
        component.Services(services => services.AddSingleton<ArtifactStorageSweeper>());
        // The validation lease policy is a Corfedo Work setting, read while Corfedo Work is configured.
        component.Contribute<PlatformWork>(work =>
        {
            var options = Runtime.Configuration.Settings.Bind<EngineIndexingOptions>(work.Configuration);
            options.Validate();
            work.Services.AddLeaseHandler<AttemptKey, CompletionValidationHandler>(new CompletionValidationSource(options).Source,
                handler => handler.Capacity(CompletionValidationSource.Capacity));
            work.AddPeriodicJob<ReconcileInputRebuilds, InputRebuildsExecutor>(InputRebuilds.Definition, InputRebuilds.Interval)
                .AddPeriodicJob<SweepArtifactStorage, ArtifactStorageSweepExecutor>(ArtifactStorageSweep.Definition, ArtifactStorageSweep.Interval,
                    job => job.Lease(ArtifactStorageSweep.Lease));
        });
    }
}
