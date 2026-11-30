using Corfedo.Contracts.Access;
using Corfedo.Contracts.Ai;
using Corfedo.Features.Integrations.Conversations;
using Corfedo.Features.Integrations.Links;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Work;

namespace Corfedo.Features.Integrations;

/// <summary>The Gateway's subscriptions of the integrations area to access and conversation events.</summary>
public static class IntegrationsSubscriptions
{
    public const string Area = "integrations";

    [Subscription(Area)] public static readonly JobDefinition<MembershipRemoved> MembershipRemoved = EventSubscriptions.Define<MembershipRemoved>(Area);
    [Subscription(Area)] public static readonly JobDefinition<ConversationDeleted> ConversationDeleted = EventSubscriptions.Define<ConversationDeleted>(Area);
}

public sealed class IntegrationsEventHandler(OperationInvoker destination) : IEventHandler<MembershipRemoved>, IEventHandler<ConversationDeleted>
{
    public async ValueTask HandleAsync(MembershipRemoved message, CancellationToken cancellationToken) =>
        await destination.InvokeSystemAsync(new RemoveMemberLinks
        {
            TenantId = message.TenantId, ActorId = message.ActorId, CredentialRevision = message.CredentialRevision
        }, cancellationToken);

    public async ValueTask HandleAsync(ConversationDeleted message, CancellationToken cancellationToken) =>
        await destination.InvokeSystemAsync(new UnbindConversation { TenantId = message.TenantId, ConversationId = message.ConversationId }, cancellationToken);
}
