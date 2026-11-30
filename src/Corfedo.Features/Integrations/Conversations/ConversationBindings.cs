using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Integrations.Conversations;

/// <summary>An external thread of one installation, as one linked actor's requests in it are bound.</summary>
public sealed record ExternalThread
{
    public required Guid InstallationId { get; init; }
    public required string ChannelId { get; init; }
    public required string ThreadId { get; init; }
    public required Guid ActorId { get; init; }
}

/// <summary>
/// Which conversation a request in an external thread continues. A binding counts only at the installation's current access revision and while
/// its conversation is active; otherwise the request starts a new conversation, which <see cref="BindAsync"/> then records for the thread.
/// </summary>
public static class ConversationBindings
{
    public static Task<Guid?> FindAsync(CorfedoDbContext db, ExternalThread thread, long accessRevision, CancellationToken cancellationToken) =>
        (from binding in db.IntegrationConversationBindings.AsNoTracking()
         join conversation in db.Conversations on binding.ConversationId equals conversation.ConversationId
         where binding.InstallationId == thread.InstallationId && binding.ExternalChannelId == thread.ChannelId && binding.ExternalThreadId == thread.ThreadId
             && binding.ActorId == thread.ActorId && binding.AccessRevision == accessRevision && conversation.State == ConversationState.Active
         select (Guid?)binding.ConversationId).SingleOrDefaultAsync(cancellationToken);

    /// <summary>Binds the thread to the conversation at the access revision, replacing an earlier binding.</summary>
    public static Task BindAsync(CorfedoDbContext db, Guid tenantId, ExternalThread thread, Guid conversationId, long accessRevision, DateTimeOffset now,
        CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO channels.integration_conversation_bindings
                ("TenantId", "InstallationId", "ExternalChannelId", "ExternalThreadId", "ActorId", "ConversationId", "AccessRevision", "BoundAt")
            VALUES ({tenantId}, {thread.InstallationId}, {thread.ChannelId}, {thread.ThreadId}, {thread.ActorId}, {conversationId}, {accessRevision}, {now})
            ON CONFLICT ("InstallationId", "ExternalChannelId", "ExternalThreadId", "ActorId")
            DO UPDATE SET "ConversationId" = excluded."ConversationId", "AccessRevision" = excluded."AccessRevision", "BoundAt" = excluded."BoundAt"
            """, cancellationToken);
}
