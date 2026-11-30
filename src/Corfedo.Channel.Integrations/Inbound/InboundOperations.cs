using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Conversations;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Integrations.Inbound;

/// <summary>A provider user's linked actor in the installation; null when the user is not linked. Invoked for the installation's tenant.</summary>
[Operation("integrations.inbound.requester", PlatformRole.Integrations)]
public sealed record FindRequester : ITenantSystemOperation<Guid?>
{
    public required Guid TenantId { get; init; }
    public required Guid InstallationId { get; init; }
    public required string ExternalUserId { get; init; }
}

public sealed class FindRequesterHandler(CorfedoDbContext db) : IOperationHandler<FindRequester, Guid?>
{
    public async ValueTask<Guid?> Handle(FindRequester request, CancellationToken cancellationToken) =>
        await db.IntegrationAccountLinks.AsNoTracking()
            .Where(x => x.InstallationId == request.InstallationId && x.ExternalUserId == request.ExternalUserId).Select(x => (Guid?)x.ActorId)
            .SingleOrDefaultAsync(cancellationToken);
}

/// <summary>The conversation a request in an external thread continues (<see cref="ConversationBindings.FindAsync"/>). Invoked for the installation's tenant.</summary>
[Operation("integrations.conversation_bindings.find", PlatformRole.Integrations)]
public sealed record FindConversationBinding : ITenantSystemOperation<Guid?>
{
    public required Guid TenantId { get; init; }
    public required ExternalThread Thread { get; init; }
    public required long AccessRevision { get; init; }
}

public sealed class FindConversationBindingHandler(CorfedoDbContext db) : IOperationHandler<FindConversationBinding, Guid?>
{
    public async ValueTask<Guid?> Handle(FindConversationBinding request, CancellationToken cancellationToken) =>
        await ConversationBindings.FindAsync(db, request.Thread, request.AccessRevision, cancellationToken);
}

/// <summary>Whether a reply to the inbound request was recorded. Invoked for the installation's tenant.</summary>
[Operation("integrations.inbound.replies.recorded", PlatformRole.Integrations)]
public sealed record ReplyRecorded : ITenantSystemOperation<bool>
{
    public required Guid TenantId { get; init; }
    public required Guid InboundId { get; init; }
}

public sealed class ReplyRecordedHandler(CorfedoDbContext db) : IOperationHandler<ReplyRecorded, bool>
{
    public async ValueTask<bool> Handle(ReplyRecorded request, CancellationToken cancellationToken) =>
        await db.IntegrationInboundReplies.AsNoTracking().AnyAsync(x => x.InboundId == request.InboundId, cancellationToken);
}

/// <summary>Records a reply posted to the inbound request with its reason; a reply recorded before stays. Invoked for the installation's tenant.</summary>
[Operation("integrations.inbound.replies.record", PlatformRole.Integrations)]
public sealed record RecordReply : ITenantSystemOperation<Unit>
{
    public required Guid TenantId { get; init; }
    public required Guid InboundId { get; init; }
    public required IntegrationReplyReason Reason { get; init; }
}

public sealed class RecordReplyHandler(CorfedoDbContext db, TimeProvider time) : IOperationHandler<RecordReply, Unit>
{
    public async ValueTask<Unit> Handle(RecordReply request, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO channels.integration_inbound_replies ("InboundId", "TenantId", "Reason", "CreatedAt")
            VALUES ({request.InboundId}, {request.TenantId}, {(int)request.Reason}, {time.GetUtcNow()})
            ON CONFLICT ("InboundId") DO NOTHING
            """, cancellationToken);
        return default;
    }
}

/// <summary>
/// Records why a question got neither an answer nor a reply, replacing an earlier reason. A request that is not a question records nothing.
/// An installation operation: the request's tenant, which a deployment app's request may lack, is data.
/// </summary>
[Operation("integrations.inbound.unanswered.record", PlatformRole.Integrations)]
public sealed record RecordUnanswered : IInstallationOperation<Unit>
{
    public required Guid InboundId { get; init; }
    public required IntegrationUnansweredReason Reason { get; init; }
}

public sealed class RecordUnansweredHandler(CorfedoDbContext db, TimeProvider time) : IOperationHandler<RecordUnanswered, Unit>
{
    public async ValueTask<Unit> Handle(RecordUnanswered request, CancellationToken cancellationToken)
    {
        await UnansweredRecords.RecordAsync(db, request.InboundId, request.Reason, time.GetUtcNow(), cancellationToken);
        return default;
    }
}

/// <summary>Records why a question got neither an answer nor a reply, replacing an earlier reason; a request that is not a question records nothing.</summary>
public static class UnansweredRecords
{
    public static Task RecordAsync(CorfedoDbContext db, Guid inboundId, IntegrationUnansweredReason reason, DateTimeOffset now, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO channels.integration_inbound_unanswered ("InboundId", "Reason", "RecordedAt")
            SELECT "InboundId", {(int)reason}, {now} FROM channels.integration_inbound_records
            WHERE "InboundId" = {inboundId} AND "Question" IS NOT NULL
            ON CONFLICT ("InboundId") DO UPDATE SET "Reason" = excluded."Reason", "RecordedAt" = excluded."RecordedAt"
            """, cancellationToken);
}
