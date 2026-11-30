using Corfedo.Data.Context;
using Corfedo.Work;

namespace Corfedo.Features.Fleet.Reconciliation;

/// <summary>
/// A reconciliation run's hold on its record, which the run's steps use in every transaction that commits its output: the guard locks the
/// record and requires the run's lease until the transaction ends, and the completion applies the run's result in the transaction that
/// records the domain's outcome. Control's reconcilers hold through their run; code that claims a record by key holds through its lease.
/// </summary>
public sealed class FleetHold
{
    private readonly Func<WorkTransaction, CancellationToken, ValueTask> _guard;
    private readonly Func<WorkTransaction, ReconcileResult, CancellationToken, ValueTask> _complete;

    private FleetHold(Func<WorkTransaction, CancellationToken, ValueTask> guard, Func<WorkTransaction, ReconcileResult, CancellationToken, ValueTask> complete)
    {
        _guard = guard;
        _complete = complete;
    }

    public static FleetHold Of<TKey>(ReconcileRun<TKey> run) where TKey : notnull => new(run.GuardAsync, run.CompleteAsync);

    public static FleetHold Of<TKey>(Lease<TKey> lease, LeaseOperations leases, ReconcileOperations reconcile) where TKey : notnull =>
        new((transaction, ct) => leases.GuardAsync(lease, transaction, ct), (transaction, result, ct) => reconcile.CompleteAsync(lease, transaction, result, ct));

    /// <summary>Requires the hold in the context's open transaction; throws <see cref="LeaseLostException"/> when the run lost its record.</summary>
    public ValueTask GuardAsync(CorfedoDbContext db, CancellationToken ct) => _guard(db.Database.WorkTransaction(), ct);

    /// <summary>Applies the run's result in the context's open transaction, guarded like <see cref="GuardAsync"/>.</summary>
    public ValueTask CompleteAsync(CorfedoDbContext db, ReconcileResult result, CancellationToken ct) => _complete(db.Database.WorkTransaction(), result, ct);
}
