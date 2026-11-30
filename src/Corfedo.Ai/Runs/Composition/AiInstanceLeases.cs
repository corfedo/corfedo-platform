using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Ai.Runs.Composition;

/// <summary>
/// The Corfedo Work operations of runs (<see cref="AgentRunWork"/>) in the AI API and the executor, which make instances due, ask their
/// holders to stop and wake journal readers. Only an executor registers the lease source, with its handler; scheduling and cancellation
/// requests need no registration, so any other process claims nothing.
/// </summary>
public sealed class AiInstanceLeases : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<DurableWork>();
        component.Services(services => services.AddSingleton<AgentRunWork>());
    }
}
