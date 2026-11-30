using Corfedo.Features.Fleet.NodeChanges;
using Corfedo.Runtime.Changes.Composition;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling.Composition;
using Corfedo.Runtime.Scheduling;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Fleet.Composition;

/// <summary>
/// Control's fleet: what its fleet operations and the engine fleet endpoints use, including <see cref="FleetDemand"/>, through which they
/// request reconciliation runs on Corfedo Work, and the node change jobs (<see cref="NodeChangeWork"/>) they request. The change-feed sweep
/// reads the feed's retention. The node change jobs and the events that wake placements run in <see cref="ControlFleetConsumer"/>.
/// </summary>
public sealed class ControlFleet : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<FleetSettings>().Requires<ChangeFeedSettings>().Requires<DurableEvents>();
        component.Services(services => services.AddSingleton<FleetDemand>());
        component.Contribute<PlatformWork>(work => work.AddJobDefinition(NodeChangeWork.Definition));
    }
}
