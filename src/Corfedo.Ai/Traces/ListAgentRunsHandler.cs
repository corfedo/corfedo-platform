using System.Buffers.Text;
using System.Globalization;
using System.Text;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Traces;

/// <summary>
/// Runs of active conversations newest first, with ties broken by descending ID: the caller's own runs in conversations they own, or with
/// All every run of the tenant. The cursor holds the scope and the last scanned row's creation time and ID. Rows show the run's turn, the
/// committed cost with Costs and, in the Own scope with Content, the question and title; the All scope shows neither for any run, the
/// caller's own included, so listing discloses no content. Title queries search the caller's own runs and keep only rows whose Content the caller may see.
/// </summary>
public sealed class ListAgentRunsHandler(CorfedoDbContext db, AgentTraceAccess traces)
    : IOperationHandler<ListAgentRunsRequest, ListAgentRunsResponse>
{
    public async ValueTask<ListAgentRunsResponse> Handle(ListAgentRunsRequest request, CancellationToken cancellationToken)
    {
        var scopes = await traces.ScopesAsync(cancellationToken);
        var scope = request.Scope == AiTraceScope.Own ? scopes.OwnRuns : scopes.EveryRun;
        if (scope == AgentTraceLevels.None) throw new OperationFailure(FailureCode.PermissionDenied, "Runs of this scope are not available to the caller.");
        if (request.Query is not null && (request.Scope != AiTraceScope.Own || (scope & AgentTraceLevels.Content) == 0))
            throw new OperationFailure(FailureCode.PermissionDenied, "Searching conversation titles needs Content and is limited to the caller's own runs.");
        var viewer = traces.Viewer;
        var own = request.Scope == AiTraceScope.Own;

        var runs = request.Cursor is { } cursor ? After(Decode(cursor, request.Scope)) : db.AgentRuns;
        var scoped = from run in runs.AsNoTracking()
                     join conversation in db.Conversations.AsNoTracking() on run.ConversationId equals conversation.ConversationId
                     where conversation.State == ConversationState.Active
                     select new { Run = run, conversation.Title, conversation.OwnerActorId };
        if (request.Scope == AiTraceScope.Own) scoped = scoped.Where(x => x.Run.EffectiveActorId == viewer && x.OwnerActorId == viewer);
        else if (request.ActorId is { } actor) scoped = scoped.Where(x => x.Run.EffectiveActorId == actor);
        var origins = request.Cursor is null
            ? await scoped.Select(x => x.Run.Origin).Distinct().ToListAsync(cancellationToken)
            : [];
        if (request.Origin is { } origin) scoped = scoped.Where(x => x.Run.Origin == (AgentRunOrigin)origin);
        if (request.ProfileId is { } profile) scoped = scoped.Where(x => x.Run.ProfileId == profile);
        if (request.From is { } from) scoped = scoped.Where(x => x.Run.CreatedAt >= from);
        if (request.To is { } to) scoped = scoped.Where(x => x.Run.CreatedAt < to);
        scoped = request.Outcome switch
        {
            AiTraceRunFilter.Running => scoped.Where(x => x.Run.Outcome == null),
            AiTraceRunFilter.Completed => scoped.Where(x => x.Run.Outcome == AgentRunOutcome.Completed),
            AiTraceRunFilter.Limited => scoped.Where(x => x.Run.Outcome >= AgentRunOutcome.CompletedBudgetLimited && x.Run.Outcome <= AgentRunOutcome.CostCapReached),
            AiTraceRunFilter.Failed => scoped.Where(x => x.Run.Outcome >= AgentRunOutcome.StructuredOutputInvalid && x.Run.Outcome <= AgentRunOutcome.Failed),
            AiTraceRunFilter.Cancelled => scoped.Where(x => x.Run.Outcome == AgentRunOutcome.Cancelled),
            _ => scoped
        };
        if (request.Query is { } query)
        {
            var lowered = query.ToLowerInvariant();
            scoped = scoped.Where(x => x.Title.ToLower().Contains(lowered));
        }
        var rows = await scoped.OrderByDescending(x => x.Run.CreatedAt).ThenByDescending(x => x.Run.Id).Take(request.Limit + 1)
            .Select(x => new
            {
                x.Run.Id, x.Run.ConversationId, x.Title, x.OwnerActorId, x.Run.EffectiveActorId, x.Run.Authority, x.Run.Origin, x.Run.ClientName,
                x.Run.ClientVersion, x.Run.ProfileId, x.Run.Model, x.Run.Outcome, x.Run.CreatedAt, x.Run.CompletedAt, x.Run.CostCommitted,
                // The message is read for the page's rows only; its text only in the Own scope.
                Turn = db.ConversationMessages.Where(y => y.MessageId == x.Run.MessageId).Select(y => y.Ordinal).First(),
                Question = own ? db.ConversationMessages.Where(y => y.MessageId == x.Run.MessageId).Select(y => y.Text).First() : null,
                ModelCalls = db.ModelCalls.Count(y => y.TenantId == x.Run.TenantId && y.RunId == x.Run.Id),
                ToolCalls = db.ToolInvocations.Count(y => y.TenantId == x.Run.TenantId && y.RunId == x.Run.Id)
            }).ToListAsync(cancellationToken);
        var scanned = rows.Take(request.Limit).ToList();
        // Instance states only matter for runs without an outcome; they are read for those runs alone.
        Guid[] open = [.. scanned.Where(x => x.Outcome is null).Select(x => x.Id)];
        var states = (open.Length == 0 ? [] : await db.AgentInstances.AsNoTracking().Where(x => open.Contains(x.RunId)).Select(x => new { x.RunId, x.State })
            .Distinct().ToListAsync(cancellationToken)).ToLookup(x => x.RunId, x => x.State);
        var subjects = scanned.Select(x => new TracedRun { RunId = x.Id, ActorId = x.EffectiveActorId, ConversationOwner = x.OwnerActorId, Authority = x.Authority })
            .ToList();
        var levels = await traces.LevelsAsync(subjects, request.Scope, cancellationToken);
        var shown = request.Query is null ? scanned : scanned.Where(x => (levels[x.Id].Levels & AgentTraceLevels.Content) != 0).ToList();

        Guid[] actors = [.. shown.Select(x => x.EffectiveActorId).Distinct()];
        var names = await db.Memberships.IgnoreQueryFilters([CorfedoQueryFilters.SoftDeletion]).AsNoTracking().Where(x => actors.Contains(x.ActorId))
            .ToDictionaryAsync(x => x.ActorId, x => x.DisplayName, cancellationToken);
        Guid[] profileIds = [.. shown.Select(x => x.ProfileId).Distinct()];
        var profiles = await db.AgentProfiles.AsNoTracking().Where(x => profileIds.Contains(x.ProfileId) && !x.IsDeleted)
            .ToDictionaryAsync(x => x.ProfileId, x => x.Name, cancellationToken);

        return new()
        {
            Runs = [.. shown.Select(x =>
            {
                var access = levels[x.Id].Levels;
                var content = own && (access & AgentTraceLevels.Content) != 0;
                return new AiTraceRunSummary
                {
                    RunId = x.Id, ConversationId = x.ConversationId, ConversationTitle = content ? x.Title : null, Turn = x.Turn,
                    Question = content ? x.Question : null,
                    ActorId = x.EffectiveActorId, ActorName = names.GetValueOrDefault(x.EffectiveActorId), Origin = (AiRunOrigin)x.Origin,
                    ClientName = x.ClientName, ClientVersion = x.ClientVersion, ProfileId = x.ProfileId, ProfileName = profiles.GetValueOrDefault(x.ProfileId),
                    Model = x.Model, Status = TraceStatus.Of(x.Outcome, states[x.Id].Contains(AgentInstanceState.Running),
                        states[x.Id].Contains(AgentInstanceState.Runnable), states[x.Id].Contains(AgentInstanceState.Awaiting)), Outcome = (AiRunOutcome?)x.Outcome,
                    CreatedAt = x.CreatedAt, CompletedAt = x.CompletedAt, ModelCalls = x.ModelCalls, ToolCalls = x.ToolCalls,
                    Cost = (access & AgentTraceLevels.Costs) != 0 ? x.CostCommitted : null, Levels = (AiTraceLevels)access
                };
            })],
            NextCursor = rows.Count > request.Limit ? Encode(request.Scope, scanned[^1].CreatedAt, scanned[^1].Id) : null,
            OwnRuns = (AiTraceLevels)scopes.OwnRuns, EveryRun = (AiTraceLevels)scopes.EveryRun,
            Origins = [.. origins.Order().Select(x => (AiRunOrigin)x)]
        };
    }

    private IQueryable<AgentRun> After((DateTimeOffset At, Guid Id) after) => db.AgentRuns.FromSqlInterpolated(
        $"SELECT * FROM ai.runs WHERE (\"CreatedAt\", \"Id\") < ({after.At}, {after.Id})");

    private static string Encode(AiTraceScope scope, DateTimeOffset at, Guid id) => Base64Url.EncodeToString(Encoding.UTF8.GetBytes(
        $"runs\n{(int)scope}\n{at.UtcTicks.ToString(CultureInfo.InvariantCulture)}\n{id:N}"));

    private static (DateTimeOffset, Guid) Decode(string cursor, AiTraceScope scope)
    {
        try
        {
            var fields = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(cursor)).Split('\n');
            if (fields is ["runs", var bound, var ticks, var id] && bound == ((int)scope).ToString(CultureInfo.InvariantCulture)
                && long.TryParse(ticks, NumberStyles.None, CultureInfo.InvariantCulture, out var at) && at <= DateTimeOffset.MaxValue.UtcTicks
                && Guid.TryParseExact(id, "N", out var run))
                return (new DateTimeOffset(at, TimeSpan.Zero), run);
        }
        catch (FormatException) { }
        throw new OperationFailure(FailureCode.InvalidArgument, "The cursor does not belong to this listing.");
    }
}
