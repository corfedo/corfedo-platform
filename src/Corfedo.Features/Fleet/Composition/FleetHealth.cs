using Corfedo.Data.Entities.Fleet;
using Corfedo.Features.Fleet.Health;
using Corfedo.Features.Fleet.Reconciliation;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Scheduling;
using Corfedo.Troupe;
using Corfedo.Work;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Fleet.Composition;

/// <summary>
/// Control's fleet loops: placement reconciliation of repositories on a Corfedo Work reconcile source, in one pool of
/// <see cref="FleetPolicy.OperationConcurrency"/> runs; and the node health sweep (<see cref="NodeHealthMonitor"/>) and the change feed's sweep,
/// each once per interval across Control's replicas.
/// </summary>
public sealed class FleetHealth : IComponent
{
    public const string Pool = "fleet";

    public void Compose(IComponentBuilder component)
    {
        component.Requires<ControlFleet>().Requires<OperationInvocation>().Requires<DurableWork>();
        // The reconcile policies are Corfedo Work settings, read while Corfedo Work is configured.
        component.Contribute<PlatformWork>(work =>
        {
            var policy = Runtime.Configuration.Settings.Bind<FleetPolicy>(work.Configuration);
            var sources = new FleetSources(policy);
            work.Services.AddSingleton(sources);
            work.Configure(builder => builder.AddPool(Pool, policy.OperationConcurrency));
            work.Services.AddReconciler<FleetRepositoryKey, RepositoryReconciler>(sources.Repositories, source => source.Pool(Pool));
            work.AddPeriodicJob<SweepChangeFeed, SweepChangeFeedHandler>(ChangeFeedSweep.Definition, ChangeFeedSweep.Interval, job => job.Lease(TimeSpan.FromMinutes(5)))
                .AddPeriodicJob<SweepNodeHealth, NodeHealthSweep>(NodeHealthMonitor.Definition, NodeHealthMonitor.Interval, job => job.Lease(NodeHealthMonitor.Interval));
        });
    }
}
