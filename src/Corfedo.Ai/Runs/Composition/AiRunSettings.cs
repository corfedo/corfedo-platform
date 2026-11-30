using Corfedo.Ai.Context;
using Corfedo.Runtime.Configuration;
using Corfedo.Troupe;

namespace Corfedo.Ai.Runs.Composition;

/// <summary>
/// The settings of agent runs shared by the AI API and the executor: the context limits run starts and the agent loop apply
/// (<c>Ai:Context</c>).
/// </summary>
public sealed class AiRunSettings : IComponent
{
    public void Compose(IComponentBuilder component) => component.Settings<ContextLimits>();
}
