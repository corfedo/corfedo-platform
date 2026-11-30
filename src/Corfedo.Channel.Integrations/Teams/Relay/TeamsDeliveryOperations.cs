using Corfedo.Channel.Integrations.Deliveries;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Integrations.Teams.Relay;

/// <summary>The Teams record of a delivery a relay claimed. Invoked for the delivery's tenant.</summary>
[Operation("integrations.teams_deliveries.read", PlatformRole.Integrations)]
public sealed record ReadTeamsDelivery : ITenantSystemOperation<TeamsDelivery>
{
    public required Guid TenantId { get; init; }
    public required Guid RunId { get; init; }
}

/// <summary>The fields of a Teams delivery its lease holder changes, apart from the stream's sequence.</summary>
public sealed record TeamsDeliveryProgress
{
    public required TeamsDeliveryState State { get; init; }
    public string? StreamId { get; init; }
    public DateTimeOffset? StreamStartedAt { get; init; }
    public string? ProgressMessageId { get; init; }
    public required int AnswerMessages { get; init; }

    public static TeamsDeliveryProgress Of(TeamsDelivery row) => new()
    {
        State = row.State, StreamId = row.StreamId, StreamStartedAt = row.StreamStartedAt, ProgressMessageId = row.ProgressMessageId,
        AnswerMessages = row.AnswerMessages
    };

    public void ApplyTo(TeamsDelivery row) =>
        (row.State, row.StreamId, row.StreamStartedAt, row.ProgressMessageId, row.AnswerMessages) = (State, StreamId, StreamStartedAt, ProgressMessageId, AnswerMessages);
}

/// <summary>
/// Commits a held delivery's progress in a guarded transaction: the journal cursor delivered through, the last sequence number sent in the
/// stream and, when given, the Teams record's new state. Unless <see cref="WhenWithdrawn"/>, a delivery whose conversation was deleted commits
/// nothing. Returns whether the lease still holds the delivery and whether it was withdrawn. Invoked for the delivery's tenant.
/// </summary>
[Operation("integrations.teams_deliveries.commit", PlatformRole.Integrations)]
public sealed record CommitTeamsDelivery : ITenantSystemOperation<DeliveryHold>
{
    public required Guid TenantId { get; init; }
    public required Lease<Guid> Lease { get; init; }
    public required long Cursor { get; init; }
    public required int StreamSequence { get; init; }
    public TeamsDeliveryProgress? Progress { get; init; }
    public bool WhenWithdrawn { get; init; }
}

public sealed class TeamsDeliveryHandlers(CorfedoDbContext db, DeliveryLeases leases, TimeProvider time)
    : IOperationHandler<ReadTeamsDelivery, TeamsDelivery>, IOperationHandler<CommitTeamsDelivery, DeliveryHold>
{
    public async ValueTask<TeamsDelivery> Handle(ReadTeamsDelivery request, CancellationToken cancellationToken) =>
        await db.TeamsDeliveries.AsNoTracking().SingleAsync(x => x.TenantId == request.TenantId && x.RunId == request.RunId, cancellationToken);

    public async ValueTask<DeliveryHold> Handle(CommitTeamsDelivery request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var hold = await leases.GuardAsync(db, request.TenantId, request.Lease, cancellationToken, progressed: true);
        if (hold == DeliveryHold.Lost || (hold == DeliveryHold.Withdrawn && !request.WhenWithdrawn)) return hold;
        var now = time.GetUtcNow();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE channels.integration_deliveries SET "Cursor" = greatest("Cursor", {request.Cursor}), "Revision" = "Revision" + 1, "UpdatedAt" = {now}
            WHERE "TenantId" = {request.TenantId} AND "RunId" = {request.Lease.Key}
            """, cancellationToken);
        var row = await db.TeamsDeliveries.SingleAsync(x => x.RunId == request.Lease.Key, cancellationToken);
        request.Progress?.ApplyTo(row);
        row.StreamSequence = Math.Max(row.StreamSequence, request.StreamSequence);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return hold;
    }
}
