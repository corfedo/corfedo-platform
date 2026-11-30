using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Traces;

/// <summary>A traced run with its conversation's title and owner.</summary>
internal sealed record TraceRun
{
    public required AgentRun Run { get; init; }
    public required string Title { get; init; }
    public required Guid Owner { get; init; }

    public TracedRun Subject => new() { RunId = Run.Id, ActorId = Run.EffectiveActorId, ConversationOwner = Owner, Authority = Run.Authority };
}

internal static class TraceRuns
{
    /// <summary>
    /// The run of an active conversation in the scope, with the caller's levels on it. Own holds the caller's runs in conversations they
    /// own; All needs every run's Structure. A run of a deleted conversation, a run outside the scope and a run the caller has no level on are
    /// all not found, so the response does not reveal that the run exists.
    /// </summary>
    public static async Task<(TraceRun Run, TraceAccess Access)> FindAsync(CorfedoDbContext db, AgentTraceAccess traces, Guid runId, AiTraceScope scope,
        CancellationToken cancellationToken)
    {
        if (scope == AiTraceScope.All && (await traces.ScopesAsync(cancellationToken)).EveryRun == AgentTraceLevels.None)
            throw new OperationFailure(FailureCode.PermissionDenied, "Runs of this scope are not available to the caller.");
        var viewer = traces.Viewer;
        var found = await (from run in db.AgentRuns.AsNoTracking()
                           join conversation in db.Conversations.AsNoTracking() on run.ConversationId equals conversation.ConversationId
                           where run.Id == runId && conversation.State == ConversationState.Active
                               && (scope == AiTraceScope.All || (run.EffectiveActorId == viewer && conversation.OwnerActorId == viewer))
                           select new { Run = run, conversation.Title, conversation.OwnerActorId }).SingleOrDefaultAsync(cancellationToken);
        if (found is not null)
        {
            var traced = new TraceRun { Run = found.Run, Title = found.Title, Owner = found.OwnerActorId };
            var access = await traces.LevelsAsync(traced.Subject, scope, cancellationToken);
            if (access.Levels != AgentTraceLevels.None) return (traced, access);
        }
        throw new OperationFailure(FailureCode.NotFound, "The run does not exist.");
    }
}
