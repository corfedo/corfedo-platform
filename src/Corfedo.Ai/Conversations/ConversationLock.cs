using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Conversations;

/// <summary>
/// Locks one of the actor's active conversations for the caller's transaction; other actors' and deleted conversations are not disclosed.
/// Writers lock the conversation before any of its runs.
/// </summary>
internal static class ConversationLock
{
    public static async Task<Conversation> LockAsync(CorfedoDbContext db, Guid tenant, Guid actor, Guid id, CancellationToken cancellationToken)
    {
        var conversation = await db.Conversations.FromSqlInterpolated(
                $"SELECT * FROM ai.conversations WHERE \"TenantId\" = {tenant} AND \"ConversationId\" = {id} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        return conversation is null || conversation.OwnerActorId != actor || conversation.State != ConversationState.Active
            ? throw new OperationFailure(FailureCode.NotFound, "The conversation does not exist.") : conversation;
    }
}
