using Corfedo.Features.Fleet.NodeChanges;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Work;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Fleet.Composition;

/// <summary>
/// What the Fleet operator operations use in the operator command process, over Corfedo Work's store: <see cref="FleetDemand"/>, through which a
/// serving policy change invalidates the reconcile sources, and the node change job definition, which an enrollment change requests for Control.
/// </summary>
public static class OperatorFleet
{
    public static void Register(IServiceCollection services)
    {
        DurableWork.AddStore(services);
        services.AddSingleton<ReconcileOperations>().AddSingleton<FleetDemand>().AddJobDefinition(NodeChangeWork.Definition);
    }
}
