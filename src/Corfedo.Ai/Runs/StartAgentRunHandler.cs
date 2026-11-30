using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Ai.Conversations;
using Corfedo.Ai.Profiles;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Runs;

/// <summary>
/// Sends a user message and starts its run. One transaction stores the message, a new conversation when none is named, and the run as
/// <see cref="RunStarts"/> describes. Without a profile the message uses its client channel's profile, or else the tenant's default profile. A repeated client message ID returns
/// the stored message and its latest run when the request is the same; a start that does not start a run stores nothing.
/// </summary>
public sealed class StartAgentRunHandler(CorfedoDbContext db, ICurrentActor invocation, RunStarts starts, RunProvenance provenance, TimeProvider time)
    : IOperationHandler<StartAgentRunRequest, StartAgentRunResponse>
{
    /// <summary>A new conversation's title is the first line of its first message, at most this long.</summary>
    public const int MaximumTitleLength = 80;

    public async ValueTask<StartAgentRunResponse> Handle(StartAgentRunRequest request, CancellationToken cancellationToken)
    {
        var (tenant, actor) = (invocation.TenantId, invocation.ActorId);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await LockClientMessageAsync(tenant, actor, request.ClientMessageId, cancellationToken);
        var fingerprint = RequestFingerprint.Of(request);
        if (await db.ConversationMessages.AsNoTracking().SingleOrDefaultAsync(x => x.AuthorActorId == actor && x.ClientMessageId == request.ClientMessageId,
                cancellationToken) is { } existing)
            return await RepeatAsync(request, fingerprint, existing, cancellationToken);

        await AiConfigurationLock.AcquireSharedAsync(db, tenant, cancellationToken);
        var now = time.GetUtcNow();
        var conversation = request.ConversationId is { } conversationId ? await ConversationLock.LockAsync(db, tenant, actor, conversationId, cancellationToken) : null;
        if (conversation is not null && !provenance.MayContinue(conversation)) return new() { Outcome = StartAgentRunOutcome.OtherSource };
        if (conversation is not null && await starts.BusyAsync(conversation.ConversationId, cancellationToken))
            return new() { Outcome = StartAgentRunOutcome.ConversationBusy };
        var profile = request.ProfileId ?? await ClientAgents.RequiredProfileAsync(db, provenance.Origin, cancellationToken)
            ?? await db.AiTenantSettings.AsNoTracking().Select(x => x.DefaultProfileId).SingleOrDefaultAsync(cancellationToken);
        if (profile is not { } profileId) return new() { Outcome = StartAgentRunOutcome.NoProfile };
        var previousMessage = conversation?.MessageCount > 0 ? conversation.LastActivityAt : (DateTimeOffset?)null;
        var references = request.ContextReferences.Select(RunContextReferences.Store).ToList();
        var (prepared, outcome, limit) = await starts.PrepareAsync(actor, new()
        {
            ConversationId = conversation?.ConversationId, ProfileId = profileId, Sources = request.Sources, References = references,
            Limits = request.Limits, Tools = request.Tools, ClientTools = request.ClientTools, OutputSchema = request.OutputSchema
        }, now, cancellationToken);
        if (prepared is null) return new() { Outcome = outcome, Limit = limit };

        if (conversation is null)
        {
            conversation = new()
            {
                ConversationId = Guid.NewGuid(), TenantId = tenant, OwnerActorId = actor, Source = provenance.ConversationSource, Title = Title(request.Text),
                CreatedAt = now, LastActivityAt = now
            };
            db.Conversations.Add(conversation);
        }
        else conversation.Revision++;
        conversation.MessageCount++;
        conversation.LastActivityAt = now;
        var message = new ConversationMessage
        {
            MessageId = Guid.NewGuid(), TenantId = tenant, ConversationId = conversation.ConversationId, AuthorActorId = actor,
            ClientMessageId = request.ClientMessageId, Ordinal = conversation.MessageCount, Text = request.Text, ProfileId = prepared.Profile.ProfileId,
            ProfileVersion = prepared.Version.Version, ContextReferences = references, CreatedAt = now, RequestFingerprint = fingerprint,
            SourceRestriction = new()
            {
                Mode = (MessageSourceMode)request.Sources.Mode, RepositoryIds = [.. request.Sources.RepositoryIds], SavedContextIds = [.. request.Sources.SavedContextIds]
            }
        };
        db.ConversationMessages.Add(message);
        var run = await starts.StartAsync(prepared, message, previousMessage, now, cancellationToken);
        return new()
        {
            Outcome = StartAgentRunOutcome.Started, ConversationId = conversation.ConversationId, MessageId = message.MessageId, RunId = run.Id,
            ProfileId = message.ProfileId
        };
    }

    // A repeat names the message's conversation (or none when the message started one) and has the fingerprint of the request that sent it;
    // the client message ID is not reusable for another request.
    private async Task<StartAgentRunResponse> RepeatAsync(StartAgentRunRequest request, byte[] fingerprint, ConversationMessage existing,
        CancellationToken cancellationToken)
    {
        var sameConversation = request.ConversationId is { } conversation ? conversation == existing.ConversationId : existing.Ordinal == 1;
        if (!sameConversation || !fingerprint.AsSpan().SequenceEqual(existing.RequestFingerprint))
            return new() { Outcome = StartAgentRunOutcome.ClientMessageConflict };
        // A retry starts another run for the same message; the latest is the current one.
        var run = await db.AgentRuns.AsNoTracking().Where(x => x.MessageId == existing.MessageId).OrderByDescending(x => x.CreatedAt).Select(x => x.Id)
            .FirstAsync(cancellationToken);
        return new()
        {
            Outcome = StartAgentRunOutcome.Started, ConversationId = existing.ConversationId, MessageId = existing.MessageId, RunId = run,
            ProfileId = existing.ProfileId
        };
    }

    // Serializes starts with one client message ID, including the first message of a new conversation.
    private Task LockClientMessageAsync(Guid tenant, Guid actor, Guid clientMessageId, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({"ai-message:" + tenant.ToString("N") + ":" + actor.ToString("N") + ":" + clientMessageId.ToString("N")}, 0))",
            cancellationToken);

    private static string Title(string text)
    {
        var line = text.Trim().Split('\n', 2)[0].Trim();
        line = new string(line.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        return line.Length == 0 ? "Conversation" : line.Length <= MaximumTitleLength ? line : line[..(MaximumTitleLength - 1)] + "…";
    }
}
