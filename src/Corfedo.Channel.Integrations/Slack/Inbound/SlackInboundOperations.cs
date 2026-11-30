using Corfedo.Channel.Integrations.Deliveries;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Features.Integrations.Conversations;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Integrations.Slack.Inbound;

/// <summary>
/// Records the delivery of a run a Slack request started: binds the thread to the run's conversation and opens the delivery, due for the relay,
/// with the question as the title of the agent session it may create. A redelivered request finds its delivery recorded and changes nothing else.
/// Invoked for the installation's tenant.
/// </summary>
[Operation("integrations.slack_deliveries.open", PlatformRole.Integrations)]
public sealed record OpenSlackDelivery : ITenantSystemOperation<Unit>
{
    public required Guid TenantId { get; init; }
    public required Guid InstallationId { get; init; }
    public required long AccessRevision { get; init; }
    public required Guid InboundId { get; init; }
    public required Guid ActorId { get; init; }
    public required Guid RunId { get; init; }
    public required Guid ConversationId { get; init; }
    public required long AfterSequence { get; init; }
    public required string ChannelId { get; init; }
    public required string ThreadId { get; init; }
    public required string RecipientUserId { get; init; }
    public required string RecipientTeamId { get; init; }
    public required string Title { get; init; }
}

public sealed class OpenSlackDeliveryHandler(CorfedoDbContext db, DeliveryLeases leases, TimeProvider time) : IOperationHandler<OpenSlackDelivery, Unit>
{
    public async ValueTask<Unit> Handle(OpenSlackDelivery request, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var tenantId = request.TenantId;
        var thread = new ExternalThread { InstallationId = request.InstallationId, ChannelId = request.ChannelId, ThreadId = request.ThreadId, ActorId = request.ActorId };
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await ConversationBindings.BindAsync(db, tenantId, thread, request.ConversationId, request.AccessRevision, now, cancellationToken);
        // Not composed: a data-modifying WITH must stay at the top level.
        var opened = await db.Database.SqlQuery<Guid>($"""
            WITH delivery AS (
                INSERT INTO channels.integration_deliveries ("RunId", "TenantId", "InstallationId", "InboundId", "ActorId", "ConversationId",
                    "ExternalChannelId", "ExternalThreadId", "Cursor", "State", "Revision", "CreatedAt", "UpdatedAt")
                VALUES ({request.RunId}, {tenantId}, {request.InstallationId}, {request.InboundId}, {request.ActorId}, {request.ConversationId},
                    {request.ChannelId}, {request.ThreadId}, {request.AfterSequence}, {(int)IntegrationDeliveryState.Open}, 1, {now}, {now})
                ON CONFLICT ("RunId") DO NOTHING
                RETURNING "RunId")
            INSERT INTO channels.slack_deliveries ("RunId", "TenantId", "RecipientUserId", "RecipientTeamId", "State", "StreamedCharacters",
                "AnswerMessages", "SessionStatus", "Title")
            SELECT "RunId", {tenantId}, {request.RecipientUserId}, {request.RecipientTeamId}, {(int)SlackDeliveryState.Pending}, 0, 0,
                {(int)SlackSessionState.None}, {request.Title} FROM delivery
            RETURNING "RunId" AS "Value"
            """).ToListAsync(cancellationToken);
        if (opened.Count == 1) await leases.ScheduleAsync(db, request.RunId, Due.Now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return default;
    }
}

/// <summary>An open delivery in a Slack thread: its run, the actor it runs as and the Slack user it answers.</summary>
public sealed record SlackThreadDelivery
{
    public required Guid RunId { get; init; }
    public required Guid ActorId { get; init; }
    public required string RecipientUserId { get; init; }
}

/// <summary>The open deliveries of a Slack thread. Invoked for the installation's tenant.</summary>
[Operation("integrations.slack_deliveries.list_open_in_thread", PlatformRole.Integrations)]
public sealed record ListOpenSlackThreadDeliveries : ITenantSystemOperation<SlackThreadDelivery[]>
{
    public required Guid TenantId { get; init; }
    public required Guid InstallationId { get; init; }
    public required string ChannelId { get; init; }
    public required string ThreadId { get; init; }
}

public sealed class ListOpenSlackThreadDeliveriesHandler(CorfedoDbContext db) : IOperationHandler<ListOpenSlackThreadDeliveries, SlackThreadDelivery[]>
{
    public async ValueTask<SlackThreadDelivery[]> Handle(ListOpenSlackThreadDeliveries request, CancellationToken cancellationToken) =>
        await (from delivery in db.IntegrationDeliveries.AsNoTracking()
               join slackDelivery in db.SlackDeliveries.AsNoTracking() on delivery.RunId equals slackDelivery.RunId
               where delivery.InstallationId == request.InstallationId && delivery.ExternalChannelId == request.ChannelId
                   && delivery.ExternalThreadId == request.ThreadId && delivery.State == IntegrationDeliveryState.Open
               select new SlackThreadDelivery { RunId = delivery.RunId, ActorId = delivery.ActorId, RecipientUserId = slackDelivery.RecipientUserId })
            .ToArrayAsync(cancellationToken);
}

/// <summary>The address from which Slack opens the app's direct message (<see cref="SlackLinkPrompts.DirectMessageAsync"/>). Invoked for the installation's tenant.</summary>
[Operation("integrations.slack_apps.direct_message_address", PlatformRole.Integrations)]
public sealed record DirectMessageAddress : ITenantSystemOperation<Uri>
{
    public Guid TenantId => Installation.TenantId;
    public required IntegrationInstallation Installation { get; init; }
}

public sealed class DirectMessageAddressHandler(CorfedoDbContext db) : IOperationHandler<DirectMessageAddress, Uri>
{
    public async ValueTask<Uri> Handle(DirectMessageAddress request, CancellationToken cancellationToken) =>
        await SlackLinkPrompts.DirectMessageAsync(db, request.Installation, cancellationToken);
}
