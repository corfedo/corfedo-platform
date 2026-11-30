using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Runtime.Configuration;
using Corfedo.Troupe;

namespace Corfedo.Features.Indexing.Composition;

/// <summary>The build limits (<c>Indexing:Builds</c>): claims and cache affinity, leases, completion validation, the artifact storage sweep and the cache purge feed retention.</summary>
public sealed class IndexingSettings : IComponent
{
    public void Compose(IComponentBuilder component) => component.Settings<EngineIndexingOptions>();
}
