using Corfedo.Features.Repositories.Composition;
using Corfedo.Runtime.Scheduling.Composition;
using Corfedo.Troupe;

namespace Corfedo.Features.Indexing.Composition;

/// <summary>
/// The Gateway's indexing: build requests compute the workspace build inputs under the repository options, and build input progress also
/// reads the build limits and the engine artifact settings for the indexers that can run builds.
/// </summary>
public sealed class GatewayIndexing : IComponent
{
    public void Compose(IComponentBuilder component) => component.Requires<RepositorySettings>().Requires<IndexingSettings>().Requires<EngineArtifactSettings>()
        .Requires<DurableEvents>();
}
