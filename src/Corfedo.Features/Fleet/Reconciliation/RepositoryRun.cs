using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Fleet.Reconciliation;

/// <summary>
/// One reconciliation run of a repository's placements and publication: the serving policy revision and target build it captured when it
/// started, and its hold. Its steps commit only while the policy is still that revision, and a publication only of that target.
/// </summary>
public sealed record FleetRepositoryRun
{
    public required Guid TenantId { get; init; }
    public required long RepositoryId { get; init; }
    public required Guid TargetBuildId { get; init; }
    public required long PolicyRevision { get; init; }
    public required FleetHold Hold { get; init; }
}

/// <summary>Starts a run of a repository's reconciliation: captures the policy revision and the publication's target build.</summary>
[Operation("fleet.repository_reconciliation.start", PlatformRole.Control)]
public sealed record StartRepositoryReconciliation : ITenantSystemOperation<FleetRepositoryRun>
{
    public required Guid TenantId { get; init; }
    public required long RepositoryId { get; init; }
    public required FleetHold Hold { get; init; }
}

/// <summary>
/// Completes a run of a repository's reconciliation: records the evaluation and gives the record back with its result. A run whose policy
/// revision changed is due again at once. Otherwise a failed run records the failure and retries after the source's backoff; a converged or
/// deleted repository is converged, or waits for its retained build's retention to end; a repository whose serving build the pinned engine
/// no longer reads waits for <see cref="FleetPolicy.SafetySweep"/>, as its rebuild's acceptance wakes it; any other outcome waits for
/// <see cref="FleetPolicy.Waiting"/>.
/// </summary>
[Operation("fleet.repository_reconciliation.complete", PlatformRole.Control)]
public sealed record CompleteRepositoryReconciliation : ITenantSystemOperation<bool>
{
    public Guid TenantId => Run.TenantId;
    public required FleetRepositoryRun Run { get; init; }
    public bool Failed { get; init; }
}

public sealed class StartRepositoryReconciliationHandler(CorfedoDbContext db) : IOperationHandler<StartRepositoryReconciliation, FleetRepositoryRun>
{
    public async ValueTask<FleetRepositoryRun> Handle(StartRepositoryReconciliation request, CancellationToken ct) => new()
    {
        TenantId = request.TenantId, RepositoryId = request.RepositoryId, Hold = request.Hold,
        PolicyRevision = await db.ServingPolicies.Select(x => x.Revision).SingleAsync(ct),
        TargetBuildId = await db.RepositoryPublications.Where(x => x.RepositoryId == request.RepositoryId).Select(x => x.TargetBuildId)
            .SingleOrDefaultAsync(ct)
    };
}

public sealed class CompleteRepositoryReconciliationHandler(CorfedoDbContext db, FleetPolicy policy) : IOperationHandler<CompleteRepositoryReconciliation, bool>
{
    public const string FailureCode = "reconciliation_failed";

    public async ValueTask<bool> Handle(CompleteRepositoryReconciliation request, CancellationToken ct)
    {
        var run = request.Run;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '2s'", ct);
        await run.Hold.GuardAsync(db, ct);
        var state = await db.RepositoryReconciliations.SingleAsync(x => x.RepositoryId == run.RepositoryId, ct);
        var unchanged = await db.ServingPolicies.Select(x => x.Revision).SingleAsync(ct) == run.PolicyRevision;
        var now = await FleetDatabaseClock.ReadAsync(db, ct);
        state.LastEvaluatedAt = now;
        ReconcileResult result;
        if (!unchanged) result = ReconcileResult.Waiting(TimeSpan.Zero);
        else
        {
            state.EvaluatedPolicyRevision = run.PolicyRevision;
            if (request.Failed)
            {
                state.Outcome = ReconciliationOutcome.Failed; state.LastError = FailureCode;
                result = ReconcileResult.Failed(FailureCode);
            }
            else if (state.Outcome is ReconciliationOutcome.Converged or ReconciliationOutcome.Deleted)
            {
                // The previous build retires when its retention ends (RepositoryPlacementPlan.RetentionEnd), after reads that started before it.
                var retainUntil = await db.RepositoryPublications.Where(x => x.RepositoryId == run.RepositoryId && x.RetainedBuildId != null)
                    .Select(x => x.RetainUntil).SingleOrDefaultAsync(ct);
                result = retainUntil is { } until
                    ? ReconcileResult.Waiting(TimeSpan.FromTicks(Math.Min(policy.SafetySweep.Ticks,
                        Math.Max(0, (until - now).Ticks) + TimeSpan.FromMilliseconds(CodeReadLimits.MaximumDeadlineMilliseconds).Ticks)))
                    : ReconcileResult.Converged;
            }
            // Only an accepted rebuild ends it, and the acceptance wakes the repository.
            else if (state.Outcome == ReconciliationOutcome.Unavailable && state.LastError == ReconcileRepositoryPlacementsHandler.ServingBuildUnsupported)
                result = ReconcileResult.Waiting(policy.SafetySweep);
            else result = ReconcileResult.Waiting(policy.Waiting);
        }
        await db.SaveChangesAsync(ct);
        await run.Hold.CompleteAsync(db, result, ct);
        await transaction.CommitAsync(ct);
        return true;
    }
}
