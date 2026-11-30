using Corfedo.Ai.Runs;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;
using Corfedo.Runtime.Scheduling.Events;

namespace Corfedo.Ai.Conversations;

/// <summary>Renames one of the actor's Web conversations at its expected revision; a Slack or API conversation keeps its title.</summary>
public sealed class RenameConversationHandler(CorfedoDbContext db, ICurrentActor invocation)
    : IOperationHandler<RenameConversationRequest, RenameConversationResponse>
{
    public async ValueTask<RenameConversationResponse> Handle(RenameConversationRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var conversation = await ConversationLock.LockAsync(db, invocation.TenantId, invocation.ActorId, request.ConversationId, cancellationToken);
        if (conversation.Revision != request.ExpectedRevision)
            throw new OperationFailure(FailureCode.RevisionChanged, "The conversation changed since it was read.");
        if (conversation.Source != ConversationSource.Web)
            throw new OperationFailure(FailureCode.Conflict, "Only a conversation started in Web can be renamed.");
        conversation.Title = request.Title;
        conversation.Revision++;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Revision = conversation.Revision };
    }
}

/// <summary>
/// Deletes one of the actor's conversations in one transaction: the run in progress, if any, is cancelled as <c>ai.runs.cancel</c> does,
/// the conversation is marked deleted, the deletion is audited and <see cref="ConversationDeleted"/> is published. Its content is purged once
/// its runs have ended (<see cref="PurgeConversation"/>). The public API deletes only API conversations.
/// </summary>
public sealed class DeleteConversationHandler(CorfedoDbContext db, ICurrentActor invocation, TimeProvider time, AuditLog audit,
    AuditSource source, PlatformEvents events, RunProvenance provenance, AgentRunWork work)
    : IOperationHandler<DeleteConversationRequest, DeleteConversationResponse>
{
    public async ValueTask<DeleteConversationResponse> Handle(DeleteConversationRequest request, CancellationToken cancellationToken)
    {
        var (tenant, actor) = (invocation.TenantId, invocation.ActorId);
        var now = time.GetUtcNow();
        await using var transaction = await RunTransitions.BeginAsync(db, CancelAgentRunHandler.TransactionTimeout, cancellationToken);
        var conversation = await ConversationLock.LockAsync(db, tenant, actor, request.ConversationId, cancellationToken);
        if (!provenance.MaySee(conversation)) throw new OperationFailure(FailureCode.NotFound, "The conversation does not exist.");
        var active = await db.AgentRuns.AsNoTracking().Where(x => x.ConversationId == conversation.ConversationId && x.Outcome == null)
            .Select(x => (Guid?)x.Id).SingleOrDefaultAsync(cancellationToken);
        CancelAgentRunOutcome? cancellation = active is { } run
            ? await CancelAgentRunHandler.RequestAsync(db, work, audit, source, tenant, run, actor, now, cancellationToken) : null;
        conversation.State = ConversationState.Deleted;
        conversation.Revision++;
        audit.Append(db, source, AuditActions.ConversationDeleted.For(AuditRef.Conversation(conversation.ConversationId), new() { CancelledRun = active })
            .WithTime(now));
        await events.PublishAsync(db, new ConversationDeleted { TenantId = tenant, ConversationId = conversation.ConversationId }, cancellationToken);
        await db.SaveChangesAsync(cancellationToken); await transaction.CommitAsync(cancellationToken);
        return new() { RunCancellation = cancellation };
    }
}
