using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Indexing.Completion;

/// <summary>A held validation lease with the tenant and repository of its attempt, which the finalization locks before the attempt.</summary>
public sealed record CompletionClaim
{
    public required Guid TenantId { get; init; }
    public required long RepositoryId { get; init; }
    public required Lease<AttemptKey> Lease { get; init; }
    public Guid BuildId => Lease.Key.BuildId;
    public int AttemptNumber => Lease.Key.AttemptNumber;
}

/// <summary>
/// Starts the validation of a claimed attempt in a guarded transaction: returns the attempt and its build while the attempt is completing,
/// and otherwise ends the lease, since a revoked attempt wants no validation. Null when the lease was lost or ended. Invoked for the
/// attempt's tenant.
/// </summary>
[Operation("indexing.completions.begin", PlatformRole.Control)]
public sealed record BeginEngineCompletion : ITenantSystemOperation<ReceivedEngineCompletion?>
{
    public required Guid TenantId { get; init; }
    public required Lease<AttemptKey> Lease { get; init; }
}
public sealed record ReceivedEngineCompletion
{
    public required IndexBuildAttempt Attempt { get; init; }
    public required IndexBuild Build { get; init; }
    public override string ToString() => "ReceivedEngineCompletion { [redacted] }";
}

public sealed class BeginEngineCompletionHandler(CorfedoDbContext db, ValidationLeases leases) : IOperationHandler<BeginEngineCompletion, ReceivedEngineCompletion?>
{
    public async ValueTask<ReceivedEngineCompletion?> Handle(BeginEngineCompletion request, CancellationToken cancellationToken)
    {
        var key = request.Lease.Key;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (!await leases.GuardAsync(db, request.Lease, cancellationToken)) return null;
        var attempt = await db.IndexBuildAttempts.AsNoTracking()
            .SingleOrDefaultAsync(x => x.BuildId == key.BuildId && x.AttemptNumber == key.AttemptNumber, cancellationToken);
        if (attempt is not { State: IndexAttemptState.Completing })
        {
            await leases.EndAsync(db, request.Lease, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return null;
        }
        var build = await db.IndexBuilds.AsNoTracking().SingleAsync(x => x.BuildId == key.BuildId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Attempt = attempt, Build = build };
    }
}

/// <summary>
/// Corfedo Work operations on validation leases (<see cref="CompletionValidationLeases"/>) inside the platform's EF transactions. An attempt is
/// due from the transaction that receives its completion until a lease holder ends it; ending and scheduling in one guarded transaction gives
/// it back with its domain state. Revocation writes only the attempt's state: the holder's next guarded transaction, or the next claim, ends
/// the lease.
/// </summary>
public sealed class ValidationLeases(LeaseOperations operations)
{
    /// <summary>Guards the lease, which locks the attempt until the transaction ends; false when the lease was lost.</summary>
    public async Task<bool> GuardAsync(CorfedoDbContext db, Lease<AttemptKey> lease, CancellationToken cancellationToken)
    {
        try { await operations.GuardAsync(lease, db.Database.WorkTransaction(), cancellationToken); return true; }
        catch (LeaseLostException) { return false; }
    }

    /// <summary>Ends a guarded lease with no validation wanted.</summary>
    public async Task EndAsync(CorfedoDbContext db, Lease<AttemptKey> lease, CancellationToken cancellationToken) =>
        await operations.EndAsync(lease, db.Database.WorkTransaction(), cancellationToken: cancellationToken);

    /// <summary>Makes an attempt's validation due; the commit wakes the validators.</summary>
    public async Task ScheduleAsync(CorfedoDbContext db, AttemptKey attempt, Due due, CancellationToken cancellationToken) =>
        await operations.ScheduleAsync(db.Database.WorkTransaction(), CompletionValidationLeases.Source, attempt, due, cancellationToken: cancellationToken);
}
