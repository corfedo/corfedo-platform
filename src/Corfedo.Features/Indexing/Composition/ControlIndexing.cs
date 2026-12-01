using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Features.Indexing.Recovery;
using Corfedo.Features.Repositories.Composition;
using Corfedo.Features.Sources.Forge.Composition;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling.Composition;
using Corfedo.Runtime.Scheduling;
using Corfedo.Runtime.Security.Composition;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;
using Corfedo.Features.Indexing.Claims;
using Corfedo.Features.Indexing.Completion;
using Corfedo.Features.Indexing.Transport;

namespace Corfedo.Features.Indexing.Composition;

/// <summary>
/// Control's indexing: artifact storage, over which the indexing loops (<see cref="IndexingRecovery"/>) run. Build claims read the forge
/// credentials held in product secrets and hold the build lease source (<see cref="BuildLeaseSource"/>), which this component registers with
/// its expiry handler (<see cref="BuildLeaseExpiry"/>), so every process that claims builds also settles their expired leases. The rebuild
/// reconciler reads the build input limits. The repository events that revoke a deleted repository's builds are consumed by
/// <see cref="ControlIndexingConsumer"/>. Receipts make completion validation due over Corfedo Work (<see cref="ValidationLeases"/>); only
/// <see cref="IndexingRecovery"/> registers that lease source with its handler, so any other process claims no validation. The engine listener's indexing calls pass this Control's admission gates
/// (<see cref="IndexingIngress"/>).
/// </summary>
public sealed class ControlIndexing : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<EngineArtifacts>().Requires<IndexingSettings>().Requires<RepositorySettings>().Requires<ForgeAdapters>()
            .Requires<ProductSecrets>().Requires<DurableEvents>();
        component.Services(services => services.AddSingleton<EngineArtifactStorage>().AddSingleton<ValidationLeases>().AddSingleton<BuildClaimLeases>()
            .AddSingleton<IndexingIngress>());
        // The build lease duration is a Corfedo Work setting, read while Corfedo Work is configured.
        component.Contribute<PlatformWork>(work =>
        {
            var options = Runtime.Configuration.Settings.Bind<EngineIndexingOptions>(work.Configuration);
            options.Validate();
            var builds = new BuildLeaseSource(options);
            work.Services.AddSingleton(builds);
            work.AddLeaseSource<Guid, BuildLeaseExpiry>(builds.Source);
        });
    }
}
