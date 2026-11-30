using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Integrations.Conversations;

/// <summary>
/// Removes the external thread bindings of a deleted conversation, so the thread's next request starts a new conversation. Invoked for the
/// tenant of the deletion; a repeat finds nothing to remove.
/// </summary>
[Operation("integrations.conversation_bindings.remove", PlatformRole.Gateway)]
public sealed record UnbindConversation : ITenantSystemOperation<int>
{
    public required Guid TenantId { get; init; }
    public required Guid ConversationId { get; init; }
}

public sealed class UnbindConversationHandler(CorfedoDbContext db) : IOperationHandler<UnbindConversation, int>
{
    public async ValueTask<int> Handle(UnbindConversation request, CancellationToken cancellationToken) =>
        await db.IntegrationConversationBindings.Where(x => x.ConversationId == request.ConversationId).ExecuteDeleteAsync(cancellationToken);
}
