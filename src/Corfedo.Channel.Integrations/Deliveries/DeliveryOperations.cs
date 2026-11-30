using Corfedo.Channel.Integrations.Providers;
using Corfedo.Channel.Integrations.Sessions;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Integrations.Deliveries;

/// <summary>A held delivery as its holder starts: the delivery, its installation's provider and the workspace's address.</summary>
public sealed record DeliveryRecord
{
    public required IntegrationDelivery Delivery { get; init; }
    public required IntegrationProvider Provider { get; init; }
    public required string WorkspaceSlug { get; init; }
}

/// <summary>The delivery a relay claimed, with its installation's provider and its workspace's address. Invoked for the delivery's tenant.</summary>
[Operation("integrations.deliveries.read", PlatformRole.Integrations)]
public sealed record ReadDelivery : ITenantSystemOperation<DeliveryRecord>
{
    public required Guid TenantId { get; init; }
    public required Guid RunId { get; init; }
}

/// <summary>
/// Records a failed attempt of a held delivery, its code and time, and gives the delivery back due after <see cref="Backoff"/>, in one guarded
/// transaction. A delivery whose conversation was deleted records nothing and is reported withdrawn. Invoked for the delivery's tenant.
/// </summary>
[Operation("integrations.deliveries.record_failure", PlatformRole.Integrations)]
public sealed record RecordDeliveryFailure : ITenantSystemOperation<DeliveryHold>
{
    public required Guid TenantId { get; init; }
    public required Lease<Guid> Lease { get; init; }
    public required string ErrorCode { get; init; }
    public required TimeSpan Backoff { get; init; }
}

/// <summary>
/// Ends a held delivery and its lease and, in the same transaction, hands its session to the oldest waiting request, or deletes it when none
/// waits, when the delivery's request holds it. Without an error code the delivery is delivered, with what its reader was shown: how the run ended and whether answer text was
/// delivered. With one it failed, and the failure is recorded as its last attempt; while the failed delivery's run has not ended, its session
/// stays held. False when the lease was lost, which changes nothing. Invoked for the session's tenant.
/// </summary>
[Operation("integrations.deliveries.end", PlatformRole.Integrations)]
public sealed record EndDelivery : ITenantSystemOperation<bool>
{
    public Guid TenantId => Session.TenantId;
    public required IntegrationSessionKey Session { get; init; }
    public required Guid InboundId { get; init; }
    public required Lease<Guid> Lease { get; init; }
    public string? ErrorCode { get; init; }
    public IntegrationRunEnding? Ending { get; init; }
    public bool Answered { get; init; }
    /// <summary>The run's failure category when <see cref="Ending"/> is <see cref="IntegrationRunEnding.Failed"/> and the run recorded one.</summary>
    public string? RunFailure { get; init; }

    public void Validate()
    {
        if (ErrorCode is null != Ending is not null)
            throw new ArgumentException("A delivered end records what it showed; a failed one does not.", nameof(Ending));
        if (RunFailure is not null && (Ending != IntegrationRunEnding.Failed || RunFailure.Length is 0 or > 64))
            throw new ArgumentException("A run failure is recorded with a failed run's ending only.", nameof(RunFailure));
    }
}

/// <summary>
/// Ends a held delivery whose conversation was deleted as withdrawn, with its lease, clears the conversation content the providers' records
/// hold for it, and in the same transaction hands its session to the oldest waiting request, or deletes it when none waits, when the delivery's
/// request holds it: that request starts a new conversation, so it need not wait for the deleted conversation's run. False when the lease was lost, which changes nothing.
/// Invoked for the session's tenant.
/// </summary>
[Operation("integrations.deliveries.end_withdrawn", PlatformRole.Integrations)]
public sealed record EndWithdrawnDelivery : ITenantSystemOperation<bool>
{
    public Guid TenantId => Session.TenantId;
    public required IntegrationSessionKey Session { get; init; }
    public required Guid InboundId { get; init; }
    public required Lease<Guid> Lease { get; init; }
}

public sealed class DeliveryHandlers(CorfedoDbContext db, DeliveryLeases leases, LeaseOperations operations, IEnumerable<IIntegrationProvider> providers,
    TimeProvider time)
    : IOperationHandler<ReadDelivery, DeliveryRecord>, IOperationHandler<RecordDeliveryFailure, DeliveryHold>, IOperationHandler<EndDelivery, bool>,
        IOperationHandler<EndWithdrawnDelivery, bool>
{
    public async ValueTask<DeliveryRecord> Handle(ReadDelivery request, CancellationToken cancellationToken)
    {
        var delivery = await db.IntegrationDeliveries.AsNoTracking().SingleAsync(x => x.TenantId == request.TenantId && x.RunId == request.RunId,
            cancellationToken);
        return new()
        {
            Delivery = delivery,
            Provider = await db.IntegrationInstallations.AsNoTracking().Where(x => x.InstallationId == delivery.InstallationId).Select(x => x.Provider)
                .SingleAsync(cancellationToken),
            WorkspaceSlug = await db.Tenants.AsNoTracking().Where(x => x.TenantId == request.TenantId).Select(x => x.Slug).SingleAsync(cancellationToken)
        };
    }

    public async ValueTask<DeliveryHold> Handle(RecordDeliveryFailure request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var hold = await leases.GuardAsync(db, request.TenantId, request.Lease, cancellationToken);
        if (hold != DeliveryHold.Held) return hold;
        var now = time.GetUtcNow();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE channels.integration_deliveries SET "Attempts" = "Attempts" + 1, "LastErrorCode" = {request.ErrorCode}, "LastFailedAt" = {now},
                "Revision" = "Revision" + 1, "UpdatedAt" = {now}
            WHERE "TenantId" = {request.TenantId} AND "RunId" = {request.Lease.Key}
            """, cancellationToken);
        await leases.EndAsync(db, request.Lease, cancellationToken);
        await leases.ScheduleAsync(db, request.Lease.Key, Due.After(request.Backoff), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return hold;
    }

    public async ValueTask<bool> Handle(EndDelivery request, CancellationToken cancellationToken)
    {
        var session = request.Session;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = time.GetUtcNow();
        var held = await IntegrationSessionLocks.LockHeldAsync(db, session, request.InboundId, cancellationToken);
        if (await leases.GuardAsync(db, session.TenantId, request.Lease, cancellationToken) == DeliveryHold.Lost) return false;
        var runId = request.Lease.Key;
        if (request.Ending is { } ending)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE channels.integration_deliveries SET "State" = {(int)IntegrationDeliveryState.Delivered}, "Answered" = {request.Answered},
                    "RunEnding" = {(int)ending}, "RunFailure" = {request.RunFailure}, "Revision" = "Revision" + 1, "UpdatedAt" = {now}
                WHERE "TenantId" = {session.TenantId} AND "RunId" = {runId}
                """, cancellationToken);
        else
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE channels.integration_deliveries SET "State" = {(int)IntegrationDeliveryState.Failed}, "Attempts" = "Attempts" + 1,
                    "LastErrorCode" = {request.ErrorCode}, "LastFailedAt" = {now}, "Revision" = "Revision" + 1, "UpdatedAt" = {now}
                WHERE "TenantId" = {session.TenantId} AND "RunId" = {runId}
                """, cancellationToken);
        await leases.EndAsync(db, request.Lease, cancellationToken);
        if (held && (request.ErrorCode is null || !await db.AgentRuns.AnyAsync(x => x.Id == runId && x.Outcome == null, cancellationToken)))
            await IntegrationSessionLocks.HandOverAsync(db, operations, session, cancellationToken);
        else await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async ValueTask<bool> Handle(EndWithdrawnDelivery request, CancellationToken cancellationToken)
    {
        var session = request.Session;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = time.GetUtcNow();
        var held = await IntegrationSessionLocks.LockHeldAsync(db, session, request.InboundId, cancellationToken);
        if (await leases.GuardAsync(db, session.TenantId, request.Lease, cancellationToken) == DeliveryHold.Lost) return false;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE channels.integration_deliveries SET "State" = {(int)IntegrationDeliveryState.Withdrawn}, "WithdrawnAt" = coalesce("WithdrawnAt", {now}),
                "Revision" = "Revision" + 1, "UpdatedAt" = {now}
            WHERE "TenantId" = {session.TenantId} AND "RunId" = {request.Lease.Key}
            """, cancellationToken);
        // The content is cleared here too, for a deletion the relay learned of from the conversation before the withdrawal arrived.
        foreach (var provider in providers) await provider.ClearWithdrawnAsync(db, [request.Lease.Key], cancellationToken);
        await leases.EndAsync(db, request.Lease, cancellationToken);
        if (held) await IntegrationSessionLocks.HandOverAsync(db, operations, session, cancellationToken);
        else await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
