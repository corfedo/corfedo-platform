using Corfedo.Data.Entities.Fleet;
using Corfedo.Work;

namespace Corfedo.Features.Fleet.Reconciliation;

/// <summary>
/// The fleet reconcile sources (<see cref="FleetReconcileSources"/>) that Control runs, with the policy of <see cref="FleetPolicy"/>: runs hold
/// their record for <see cref="FleetPolicy.Claim"/>, a converged record runs again after <see cref="FleetPolicy.SafetySweep"/>, and failed runs
/// retry after a backoff from one second, doubling per consecutive failure up to 30 seconds.
/// </summary>
public sealed class FleetSources(FleetPolicy policy)
{
    public ReconcileSource<FleetRepositoryKey> Repositories { get; } = FleetReconcileSources.DefineRepositories(Policy(policy));

    private static ReconcilePolicy Policy(FleetPolicy policy) => new()
    {
        Lease = new() { Duration = policy.Claim, FailureBackoff = Backoff.Exponential(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30)) },
        ResyncInterval = policy.SafetySweep
    };
}
