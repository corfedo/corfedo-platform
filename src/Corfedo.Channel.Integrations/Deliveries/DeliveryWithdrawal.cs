using Corfedo.Channel.Integrations.Providers;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Integrations.Deliveries;

/// <summary>
/// Withdraws the open deliveries of a deleted conversation: each is asked to stop and made due at once, so one that waits for its next attempt
/// is claimed now, and its lease holder then closes what the provider shows and ends it as withdrawn. The conversation content the providers'
/// records hold for them, such as a Slack question's title, is cleared (<see cref="IIntegrationProvider.ClearWithdrawnAsync"/>). Invoked for the tenant of the deletion; a repeat changes nothing. Returns the deliveries withdrawn.
/// </summary>
[Operation("integrations.deliveries.withdraw", PlatformRole.Integrations)]
public sealed record WithdrawConversationDeliveries : ITenantSystemOperation<int>
{
    public required Guid TenantId { get; init; }
    public required Guid ConversationId { get; init; }
}

public sealed class WithdrawConversationDeliveriesHandler(CorfedoDbContext db, DeliveryLeases leases, IEnumerable<IIntegrationProvider> providers, TimeProvider time)
    : IOperationHandler<WithdrawConversationDeliveries, int>
{
    public async ValueTask<int> Handle(WithdrawConversationDeliveries request, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Not composed: a data-modifying statement cannot be a subquery.
        var withdrawn = await db.Database.SqlQuery<Guid>($"""
            UPDATE channels.integration_deliveries SET "WithdrawnAt" = {now}, "Revision" = "Revision" + 1, "UpdatedAt" = {now}
            WHERE "TenantId" = {request.TenantId} AND "ConversationId" = {request.ConversationId}
                AND "State" = {(int)IntegrationDeliveryState.Open} AND "WithdrawnAt" IS NULL
            RETURNING "RunId" AS "Value"
            """).ToListAsync(cancellationToken);
        if (withdrawn.Count > 0)
            foreach (var provider in providers) await provider.ClearWithdrawnAsync(db, withdrawn, cancellationToken);
        await leases.WithdrawAsync(db, withdrawn, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return withdrawn.Count;
    }
}

/// <summary>The integrations role's subscription to conversation deletions, which withdraws the conversation's open deliveries.</summary>
public static class DeliverySubscriptions
{
    public const string Area = "integration_delivery";

    [Subscription(Area)] public static readonly JobDefinition<ConversationDeleted> ConversationDeleted = EventSubscriptions.Define<ConversationDeleted>(Area);
}

public sealed class DeliveryEventHandler(OperationInvoker destination) : IEventHandler<ConversationDeleted>
{
    public async ValueTask HandleAsync(ConversationDeleted message, CancellationToken cancellationToken) =>
        await destination.InvokeSystemAsync(new WithdrawConversationDeliveries { TenantId = message.TenantId, ConversationId = message.ConversationId }, cancellationToken);
}
