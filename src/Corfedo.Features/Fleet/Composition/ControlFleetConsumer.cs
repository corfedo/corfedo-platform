using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Repositories;
using Corfedo.Features.Fleet.NodeChanges;
using Corfedo.Features.Fleet.Reconciliation;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Troupe;

namespace Corfedo.Features.Fleet.Composition;

/// <summary>
/// The node change jobs (<see cref="NodeChangeWork"/>) and the subscriptions to build and repository events (<see cref="FleetSubscriptions"/>),
/// which wake the placements of <see cref="ControlFleet"/>.
/// </summary>
public sealed class ControlFleetConsumer : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<ControlFleet>().Requires<DurableWork>();
        component.Contribute<PlatformWork>(work => work.AddJob<WakeChangedNode, NodeChangeExecutor>(NodeChangeWork.Definition)
            .AddSubscription<IndexBuildAccepted, FleetEventHandler>(FleetSubscriptions.BuildAccepted)
            .AddSubscription<IndexBuildRequested, FleetEventHandler>(FleetSubscriptions.BuildRequested)
            .AddSubscription<RepositoryDeletionRequested, FleetEventHandler>(FleetSubscriptions.DeletionRequested));
    }
}
