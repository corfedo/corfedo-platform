using Corfedo.Channel.Integrations.Deliveries;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Integrations.Slack.Relay;

/// <summary>The Slack record of a delivery a relay claimed. Invoked for the delivery's tenant.</summary>
[Operation("integrations.slack_deliveries.read", PlatformRole.Integrations)]
public sealed record ReadSlackDelivery : ITenantSystemOperation<SlackDelivery>
{
    public required Guid TenantId { get; init; }
    public required Guid RunId { get; init; }
}

/// <summary>Whether a delivery of the run already uploaded the answer file of this idempotency key. Invoked for the delivery's tenant.</summary>
[Operation("integrations.slack_deliveries.upload_recorded", PlatformRole.Integrations)]
public sealed record ReadSlackDeliveryUpload : ITenantSystemOperation<bool>
{
    public required Guid TenantId { get; init; }
    public required Guid RunId { get; init; }
    public required string IdempotencyKey { get; init; }
}

/// <summary>The fields of a Slack delivery its lease holder changes.</summary>
public sealed record SlackDeliveryProgress
{
    public required SlackDeliveryState State { get; init; }
    public string? StreamTimestamp { get; init; }
    public DateTimeOffset? StreamStartedAt { get; init; }
    public string? ProgressTimestamp { get; init; }
    public required int AnswerMessages { get; init; }
    public required SlackSessionState SessionStatus { get; init; }
    public DateTimeOffset? SessionStatusAt { get; init; }
    public string? Title { get; init; }

    public static SlackDeliveryProgress Of(SlackDelivery row) => new()
    {
        State = row.State, StreamTimestamp = row.StreamTimestamp, StreamStartedAt = row.StreamStartedAt, ProgressTimestamp = row.ProgressTimestamp,
        AnswerMessages = row.AnswerMessages, SessionStatus = row.SessionStatus, SessionStatusAt = row.SessionStatusAt, Title = row.Title
    };

    public void ApplyTo(SlackDelivery row) =>
        (row.State, row.StreamTimestamp, row.StreamStartedAt, row.ProgressTimestamp, row.AnswerMessages, row.SessionStatus, row.SessionStatusAt, row.Title) =
        (State, StreamTimestamp, StreamStartedAt, ProgressTimestamp, AnswerMessages, SessionStatus, SessionStatusAt, Title);
}

/// <summary>
/// Commits a held delivery's progress in a guarded transaction: the journal cursor delivered through, the characters of the current stream and,
/// when given, the Slack record's new state and an uploaded answer file. Unless <see cref="WhenWithdrawn"/>, a
/// delivery whose conversation was deleted commits nothing. Returns whether the lease still holds the delivery and whether it was withdrawn.
/// Invoked for the delivery's tenant.
/// </summary>
[Operation("integrations.slack_deliveries.commit", PlatformRole.Integrations)]
public sealed record CommitSlackDelivery : ITenantSystemOperation<DeliveryHold>
{
    public required Guid TenantId { get; init; }
    public required Lease<Guid> Lease { get; init; }
    public required long Cursor { get; init; }
    public required int StreamedCharacters { get; init; }
    public SlackDeliveryProgress? Progress { get; init; }
    public bool WhenWithdrawn { get; init; }
    public SlackDeliveryUpload? Upload { get; init; }
}

public sealed record SlackDeliveryUpload
{
    public required string IdempotencyKey { get; init; }
    public required string ExternalFileId { get; init; }
}

public sealed class SlackDeliveryHandlers(CorfedoDbContext db, DeliveryLeases leases, TimeProvider time)
    : IOperationHandler<ReadSlackDelivery, SlackDelivery>, IOperationHandler<ReadSlackDeliveryUpload, bool>,
        IOperationHandler<CommitSlackDelivery, DeliveryHold>
{
    public async ValueTask<SlackDelivery> Handle(ReadSlackDelivery request, CancellationToken cancellationToken) =>
        await db.SlackDeliveries.AsNoTracking().SingleAsync(x => x.TenantId == request.TenantId && x.RunId == request.RunId, cancellationToken);

    public async ValueTask<bool> Handle(ReadSlackDeliveryUpload request, CancellationToken cancellationToken) =>
        await db.IntegrationDeliveryUploads.AsNoTracking().AnyAsync(x => x.RunId == request.RunId && x.IdempotencyKey == request.IdempotencyKey
            && x.ExternalFileId != null, cancellationToken);

    public async ValueTask<DeliveryHold> Handle(CommitSlackDelivery request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var hold = await leases.GuardAsync(db, request.TenantId, request.Lease, cancellationToken, progressed: true);
        if (hold == DeliveryHold.Lost || (hold == DeliveryHold.Withdrawn && !request.WhenWithdrawn)) return hold;
        var now = time.GetUtcNow();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE channels.integration_deliveries SET "Cursor" = greatest("Cursor", {request.Cursor}), "Revision" = "Revision" + 1, "UpdatedAt" = {now}
            WHERE "TenantId" = {request.TenantId} AND "RunId" = {request.Lease.Key}
            """, cancellationToken);
        var row = await db.SlackDeliveries.SingleAsync(x => x.RunId == request.Lease.Key, cancellationToken);
        request.Progress?.ApplyTo(row);
        row.StreamedCharacters = request.StreamedCharacters;
        if (request.Upload is { } upload)
            db.IntegrationDeliveryUploads.Add(new()
            {
                TenantId = request.TenantId, RunId = request.Lease.Key, IdempotencyKey = upload.IdempotencyKey, ExternalFileId = upload.ExternalFileId, CreatedAt = now
            });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return hold;
    }
}
