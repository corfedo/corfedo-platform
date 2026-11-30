using Corfedo.Runtime.Configuration;
using Corfedo.Troupe;

namespace Corfedo.Ai.Traces.Composition;

/// <summary>The installation's agent trace ceiling (<c>Ai:Traces</c>), which trace reads and trace level changes apply.</summary>
public sealed class AiTraceSettings : IComponent
{
    public void Compose(IComponentBuilder component) => component.Settings<AgentTraceOptions>();
}
