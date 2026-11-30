using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Runtime.Configuration;
using Corfedo.Troupe;

namespace Corfedo.Features.Indexing.Composition;

/// <summary>
/// The engine artifact settings (<c>Indexing:Artifacts</c>) without the shared storage: the engine's backend name of the namespace, which
/// selects the indexers that can write builds, and the build cap. The Gateway reads them for build input progress.
/// </summary>
public sealed class EngineArtifactSettings : IComponent
{
    public void Compose(IComponentBuilder component) => component.Settings<EngineArtifactStorageOptions>();
}
