using Corfedo.Ai.Files;
using Corfedo.Ai.Runs.Tools;
using Corfedo.Ai.Runs;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Runtime.Paging;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Conversations;

/// <summary>
/// The actor's active conversations of the requested source by last activity, newest first, with ties broken by descending ID; only sources
/// the invocation may see. The cursor holds the last row's activity time and ID.
/// </summary>
public sealed class ListConversationsHandler(CorfedoDbContext db, ICurrentActor invocation, RunProvenance provenance)
    : IOperationHandler<ListConversationsRequest, ListConversationsResponse>
{
    public async ValueTask<ListConversationsResponse> Handle(ListConversationsRequest request, CancellationToken cancellationToken)
    {
        var actor = invocation.ActorId;

        // Filters: owner and state, the requested source, the sources the invocation may see, and the title query.
        var conversations = request.Cursor is { } cursor ? After(Decode(cursor)) : db.Conversations;
        conversations = conversations.AsNoTracking().Where(x => x.OwnerActorId == actor && x.State == ConversationState.Active);
        if (request.Source != AiConversationSourceFilter.All)
        {
            var source = (ConversationSource)request.Source;
            conversations = conversations.Where(x => x.Source == source);
        }
        ConversationSource[] visible = [.. Enum.GetValues<ConversationSource>().Where(provenance.MaySee)];
        conversations = conversations.Where(x => visible.Contains(x.Source));
        if (request.Query is { Length: > 0 } query)
        {
            var lowered = query.ToLowerInvariant();
            conversations = conversations.Where(x => x.Title.ToLower().Contains(lowered));
        }

        var rows = await conversations
            .OrderByDescending(x => x.LastActivityAt)
            .ThenByDescending(x => x.ConversationId)
            .Take(request.Limit + 1)
            .Select(x => new AiConversationSummary
            {
                ConversationId = x.ConversationId,
                Title = x.Title,
                CreatedAt = x.CreatedAt,
                LastActivityAt = x.LastActivityAt,
                Revision = x.Revision,
                Source = (AiConversationSource)x.Source,
                Running = db.AgentRuns.Any(run => run.ConversationId == x.ConversationId && run.Outcome == null)
            }).ToListAsync(cancellationToken);
        var shown = rows.Take(request.Limit).ToArray();
        return new() { Conversations = shown, NextCursor = rows.Count > request.Limit ? Encode(shown[^1]) : null };
    }

    private IQueryable<Conversation> After((DateTimeOffset At, Guid Id) after) => db.Conversations.FromSqlInterpolated(
        $"SELECT * FROM ai.conversations WHERE (\"LastActivityAt\", \"ConversationId\") < ({after.At}, {after.Id})");

    private static string Encode(AiConversationSummary last) =>
        PageCursor.Encode("conversations", PageCursor.Text(last.LastActivityAt.UtcTicks), last.ConversationId.ToString("N"));

    private static (DateTimeOffset, Guid) Decode(string cursor)
    {
        var fields = PageCursor.Decode(cursor, "conversations", 3);
        var at = PageCursor.Id(fields[1]);
        if (at <= DateTimeOffset.MaxValue.UtcTicks && Guid.TryParseExact(fields[2], "N", out var conversation))
            return (new DateTimeOffset(at, TimeSpan.Zero), conversation);
        throw new OperationFailure(FailureCode.InvalidArgument, "The cursor does not belong to this listing.");
    }
}

/// <summary>
/// One of the actor's active conversations with a page of its messages, by ordinal, and their runs. A run's answer is the committed text of the
/// root agent's last step that wrote any, unless a later step called tools; the committed text of its other steps is listed by step with the
/// tool calls, with the artifacts it returned. A run in progress continues on its watch. Names of sources and evidence repositories are read
/// with the actor's current access, so a repository the actor can no longer read is shown without its name. Through an integration it reads
/// only conversations whose runs started through the same installation; the integrations channel checks the installation itself. The public
/// API reads only API conversations, MCP only MCP conversations.
/// A conversation its owner deleted fails with <see cref="FailureCode.ConversationDeleted"/> to a caller that could read it, until it is purged.
/// </summary>
public sealed class GetConversationHandler(CorfedoDbContext db, IApplicationAccess access, ICurrentActor invocation, RunProvenance provenance)
    : IOperationHandler<GetConversationRequest, GetConversationResponse>
{
    public async ValueTask<GetConversationResponse> Handle(GetConversationRequest request, CancellationToken cancellationToken)
    {
        var actor = invocation.ActorId;

        // The conversation, when the caller may see it.
        var conversation = await db.Conversations.AsNoTracking()
            .SingleOrDefaultAsync(x => x.ConversationId == request.ConversationId && x.OwnerActorId == actor, cancellationToken);
        if (conversation is not null && !provenance.MaySee(conversation)) conversation = null;
        if (conversation is not null && provenance.Installation is { } installation
            && !await db.AgentRuns.AsNoTracking().AnyAsync(x => x.ConversationId == conversation.ConversationId
                && x.Origin == AgentRunOrigin.Integration
                && x.CredentialReference == installation, cancellationToken))
            conversation = null;
        if (conversation is null) throw new OperationFailure(FailureCode.NotFound, "The conversation does not exist.");
        if (conversation.State == ConversationState.Deleted)
            throw new OperationFailure(FailureCode.ConversationDeleted, "The conversation was deleted.");

        // A page of messages before the requested ordinal, oldest first, and their runs.
        var before = request.BeforeOrdinal ?? int.MaxValue;
        var messages = await db.ConversationMessages.AsNoTracking()
            .Where(x => x.ConversationId == conversation.ConversationId && x.Ordinal < before)
            .OrderByDescending(x => x.Ordinal)
            .Take(request.Limit)
            .ToListAsync(cancellationToken);
        messages.Reverse();
        var messageIds = messages.Select(x => x.MessageId).ToArray();
        var runs = await db.AgentRuns.AsNoTracking()
            .Where(x => x.ConversationId == conversation.ConversationId && messageIds.Contains(x.MessageId))
            .OrderBy(x => x.CreatedAt)
            .Select(x => new
            {
                x.Id,
                x.MessageId,
                x.ProfileId,
                x.CreatedAt,
                x.CompletedAt,
                x.Outcome,
                x.FailureCategory,
                x.LastEventSequence,
                x.CancellationRequestedAt
            })
            .ToListAsync(cancellationToken);
        var runIds = runs.Select(x => x.Id).ToArray();

        var tools = await RunToolCalls.ReadAsync(db, runIds, cancellationToken);
        var roots = db.AgentInstances.Where(x => runIds.Contains(x.RunId) && x.ParentInvocationId == null);
        var texts = (await (from text in db.AgentTranscript.AsNoTracking().OfType<TranscriptAssistantText>()
                            join root in roots on text.AgentInstanceId equals root.AgentInstanceId
                            where text.Text.Length > 0 && text.StepNumber > 0
                            orderby text.Ordinal
                            select new { text.RunId, text.StepNumber, text.Text }).ToListAsync(cancellationToken))
            .GroupBy(x => x.RunId)
            .ToDictionary(x => x.Key, x => x.GroupBy(y => y.StepNumber)
                .Select(y => new AiRunStepText { StepNumber = y.Key, Text = string.Concat(y.Select(z => z.Text)) })
                .OrderBy(y => y.StepNumber)
                .ToList());

        // The answer is the text of the root's last step that wrote any, unless a later step called tools; the text of other steps goes before it.
        var answers = texts.Where(x => x.Value[^1].StepNumber > tools[x.Key].Select(y => y.StepNumber).DefaultIfEmpty().Max())
            .ToDictionary(x => x.Key, x => x.Value[^1]);

        // The status of a run in progress is its latest journaled state; at most one run of a conversation is in progress.
        var open = runs.Where(x => x.Outcome is null).Select(x => x.Id).ToArray();
        var states = await db.AgentStreamEvents.AsNoTracking()
            .Where(x => open.Contains(x.RunId) && x.Kind == AgentEventKind.StateChanged)
            .GroupBy(x => x.RunId)
            .Select(x => x.OrderByDescending(y => y.Sequence).Select(y => new { y.RunId, y.Payload }).First())
            .ToListAsync(cancellationToken);
        var status = states.ToDictionary(x => x.RunId, x => (AiRunStatus)((RunStateChangedEvent)x.Payload).Status);

        var evidence = await RunEvidence.ReadAsync(db, access, runIds, cancellationToken);
        var completions = await RunCompletions.ReadAsync(db, access, runIds, cancellationToken);
        var artifacts = await ConversationArtifacts.ReadAsync(db, runIds, cancellationToken);

        // Names of the selected sources and profiles; a repository the actor can no longer read has none.
        long[] repositoryIds = [.. messages.SelectMany(x => x.SourceRestriction.RepositoryIds).Distinct()];
        var repositories = await access.Repositories(RepositoryPermissions.CodeRead)
            .Where(x => repositoryIds.Contains(x.RepositoryId))
            .Select(x => new { x.RepositoryId, x.Name })
            .ToDictionaryAsync(x => x.RepositoryId, x => x.Name, cancellationToken);
        Guid[] contextIds = [.. messages.SelectMany(x => x.SourceRestriction.SavedContextIds).Distinct()];
        var contexts = await db.SavedRepositoryContexts.AsNoTracking()
            .Where(x => (x.ActorId == actor || x.ActorId == null) && contextIds.Contains(x.ContextId))
            .ToDictionaryAsync(x => x.ContextId, x => x.Name, cancellationToken);
        Guid[] profileIds = [.. messages.Select(x => x.ProfileId).Concat(runs.Select(x => x.ProfileId)).Distinct()];
        var profiles = await db.AgentProfiles.AsNoTracking().Where(x => profileIds.Contains(x.ProfileId) && !x.IsDeleted)
            .ToDictionaryAsync(x => x.ProfileId, x => x.Name, cancellationToken);


        var runsByMessage = runs.ToLookup(x => x.MessageId, x => new AiConversationRun
        {
            RunId = x.Id,
            CreatedAt = x.CreatedAt,
            CompletedAt = x.CompletedAt,
            Outcome = (AiRunOutcome?)x.Outcome,
            FailureCategory = x.FailureCategory,
            LastEventSequence = x.LastEventSequence,
            Answer = answers.GetValueOrDefault(x.Id)?.Text,
            Status = x.Outcome is not null ? AiRunStatus.Terminal
                : x.CancellationRequestedAt is not null ? AiRunStatus.CancelRequested
                : status.GetValueOrDefault(x.Id, AiRunStatus.Queued),
            Evidence = [.. evidence[x.Id]],
            Tools = [.. tools[x.Id]],
            Steps = [.. texts.GetValueOrDefault(x.Id, []).Where(step => step != answers.GetValueOrDefault(x.Id))],
            ProfileId = x.ProfileId,
            ProfileName = profiles.GetValueOrDefault(x.ProfileId),
            Completion = completions.GetValueOrDefault(x.Id),
            Artifacts = [.. artifacts[x.Id].Select(a => new AiRunArtifact
            {
                ArtifactId = a.ArtifactId,
                Name = a.Name,
                Path = a.Path,
                Version = a.Version,
                MediaType = a.MediaType,
                Size = a.Size
            })]
        });
        return new()
        {
            Conversation = new()
            {
                ConversationId = conversation.ConversationId,
                Title = conversation.Title,
                CreatedAt = conversation.CreatedAt,
                LastActivityAt = conversation.LastActivityAt,
                Revision = conversation.Revision,
                Source = (AiConversationSource)conversation.Source,
                Running = open.Length > 0
            },
            EarlierBeforeOrdinal = messages.Count > 0 && messages[0].Ordinal > 1 ? messages[0].Ordinal : null,
            Messages = [.. messages.Select(x => new AiConversationMessage
            {
                MessageId = x.MessageId,
                ClientMessageId = x.ClientMessageId,
                Ordinal = x.Ordinal,
                Text = x.Text,
                CreatedAt = x.CreatedAt,
                ProfileId = x.ProfileId,
                ProfileVersion = x.ProfileVersion,
                ProfileName = profiles.GetValueOrDefault(x.ProfileId),
                Sources = new()
                {
                    Mode = (AiSourceMode)x.SourceRestriction.Mode,
                    Repositories = [.. x.SourceRestriction.RepositoryIds
                        .Select(id => new AiSelectedRepository { RepositoryId = id, Name = repositories.GetValueOrDefault(id) })],
                    SavedContexts = [.. x.SourceRestriction.SavedContextIds
                        .Select(id => new AiSelectedContext { ContextId = id, Name = contexts.GetValueOrDefault(id) })]
                },
                ContextReferences = [.. x.ContextReferences.Select(RunContextReferences.Read)],
                Runs = [.. runsByMessage[x.MessageId]]
            })]
        };
    }
}
