using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Indexing.Composition;

/// <summary>
/// Engine artifact settings (<see cref="EngineArtifactSettings"/>) over the shared storage (<see cref="SharedStorage"/>) and read access to accepted
/// artifacts. Control validates and sweeps the artifacts (<see cref="ControlIndexing"/>); the Worker reads accepted artifacts only.
/// </summary>
public sealed class EngineArtifacts : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<SharedStorage>();
        component.Requires<EngineArtifactSettings>();
        component.Services(services => services.AddSingleton<EngineArtifactReader>());
    }
}
