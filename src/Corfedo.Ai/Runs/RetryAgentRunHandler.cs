using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Ai.Conversations;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Runs;

/// <summary>
/// Starts another run for the message of an ended run, in one transaction under the shared AI configuration lock and then the conversation's
/// lock, as <see cref="RunStarts"/> describes; the new run sees the conversation's earlier messages but not the message's earlier runs. A
/// retry of a run that is no longer its message's latest returns the latest, so a repeated retry starts nothing.
/// </summary>
public sealed class RetryAgentRunHandler(CorfedoDbContext db, ICurrentActor invocation, RunStarts starts, RunProvenance provenance, TimeProvider time)
    : IOperationHandler<RetryAgentRunRequest, RetryAgentRunResponse>
{
    public async ValueTask<RetryAgentRunResponse> Handle(RetryAgentRunRequest request, CancellationToken cancellationToken)
    {
        var (tenant, actor) = (invocation.TenantId, invocation.ActorId);
        var retried = await db.AgentRuns.AsNoTracking().Where(x => x.Id == request.RunId)
            .Select(x => new { x.EffectiveActorId, x.ConversationId, x.MessageId }).SingleOrDefaultAsync(cancellationToken);
        if (retried is null || retried.EffectiveActorId != actor) throw new OperationFailure(FailureCode.NotFound, "The run does not exist.");

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await AiConfigurationLock.AcquireSharedAsync(db, tenant, cancellationToken);
        var conversation = await ConversationLock.LockAsync(db, tenant, actor, retried.ConversationId, cancellationToken);
        if (!provenance.MayContinue(conversation)) return new() { Outcome = StartAgentRunOutcome.OtherSource };
        var latest = await db.AgentRuns.AsNoTracking().Where(x => x.MessageId == retried.MessageId).OrderByDescending(x => x.CreatedAt).Select(x => x.Id)
            .FirstAsync(cancellationToken);
        if (latest != request.RunId)
            return new() { Outcome = StartAgentRunOutcome.Started, RunId = latest };
        if (await starts.BusyAsync(conversation.ConversationId, cancellationToken)) return new() { Outcome = StartAgentRunOutcome.ConversationBusy };
        var message = await db.ConversationMessages.SingleAsync(x => x.MessageId == retried.MessageId, cancellationToken);
        if (message.Ordinal != conversation.MessageCount)
            throw new OperationFailure(FailureCode.Conflict, "Only the latest message of a conversation can be retried.");

        var now = time.GetUtcNow();
        var restriction = message.SourceRestriction;
        var (prepared, outcome, limit) = await starts.PrepareAsync(actor, new()
        {
            ConversationId = message.ConversationId, ProfileId = request.ProfileId, References = message.ContextReferences,
            Sources = new() { Mode = (AiSourceMode)restriction.Mode, RepositoryIds = restriction.RepositoryIds, SavedContextIds = restriction.SavedContextIds }
        }, now, cancellationToken);
        if (prepared is null) return new() { Outcome = outcome, Limit = limit };

        var previousMessage = message.Ordinal == 1 ? (DateTimeOffset?)null
            : await db.ConversationMessages.AsNoTracking().Where(x => x.ConversationId == message.ConversationId && x.Ordinal == message.Ordinal - 1)
                .Select(x => x.CreatedAt).SingleAsync(cancellationToken);
        conversation.Revision++;
        conversation.LastActivityAt = now;
        var run = await starts.StartAsync(prepared, message, previousMessage, now, cancellationToken);
        return new() { Outcome = StartAgentRunOutcome.Started, RunId = run.Id };
    }
}
