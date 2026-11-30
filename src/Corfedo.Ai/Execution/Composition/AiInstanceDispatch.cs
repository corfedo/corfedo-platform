using Corfedo.Ai.Execution.Leases;
using Corfedo.Ai.Runs.Composition;
using Corfedo.Runtime.Configuration;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Troupe;
using Corfedo.Work;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Ai.Execution.Composition;

/// <summary>
/// The dispatch of due agent instances to the executions of <see cref="AiExecutorOwner"/>: this process registers the agent instance lease
/// source (<see cref="AgentInstanceSource"/>) with <see cref="AgentInstanceHandler"/>, which claims due instances up to
/// <c>Ai:Execution:Capacity</c>.
/// </summary>
public sealed class AiInstanceDispatch : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<AiExecutorOwner>().Requires<AiInstanceLeases>();
        // The lease policy and capacity are Corfedo Work settings, read while Corfedo Work is configured.
        component.Contribute<PlatformWork>(work =>
        {
            var options = Settings.Bind<AgentExecutionOptions>(work.Configuration);
            var source = new AgentInstanceSource(options);
            work.Services.AddSingleton(source);
            work.Services.AddLeaseHandler<Guid, AgentInstanceHandler>(source.Source, handler => handler.Capacity(options.Capacity));
        });
    }
}
