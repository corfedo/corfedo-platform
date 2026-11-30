using System.Runtime.CompilerServices;
using System.Text.Json;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Ai.Runs;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Journal;

/// <summary>
/// A pull-based reader of one run's journal for the run's actor. Before each page, snapshot or heartbeat it checks the tenant permission
/// and the run's ownership again; each read is its own short database access, so the stream holds no connection or transaction while it
/// waits. A page is fetched only when the consumer has taken the previous one, so a slow consumer falls behind without holding memory or
/// blocking the run, and one beyond the replay window is reset. Between pages it waits for a journal signal of the run (<see cref="RunEventSignals"/>), at most the
/// poll interval. A watch through an integration follows only runs started through its installation; the integrations channel revalidates
/// the installation itself. A watch through the public API follows only runs of API conversations.
/// </summary>
public sealed class WatchAgentRunHandler(CorfedoDbContext db, IApplicationAccess access, ICurrentActor actor, RunProvenance provenance,
    RunEventSignals signals, RunJournalOptions options, TimeProvider time) : IStreamOperationHandler<WatchAgentRunRequest, WatchAgentRunItem>
{
    private sealed record RunCursor
    {
        public Guid EffectiveActorId { get; init; }
        public long LastEventSequence { get; init; }
        public long ReplayFloor { get; init; }
        public bool Terminal { get; init; }
        public AgentRunOrigin Origin { get; init; }
        public Guid? CredentialReference { get; init; }
        public ConversationSource Source { get; init; }
    }

    private sealed record EventRow
    {
        public long Sequence { get; init; }
        public long ExecutionVersion { get; init; }
        public short Kind { get; init; }
        public string Payload { get; init; } = "";
    }

    public async IAsyncEnumerable<WatchAgentRunItem> Handle(WatchAgentRunRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var tenant = actor.TenantId;
        using var subscription = signals.Subscribe(request.RunId);
        var cursor = request.AfterSequence;
        var gap = false;
        Guid? root = null;
        // A reader that starts caught up gets a heartbeat at once, so its consumer sees the stream open.
        var heartbeat = time.GetUtcNow();
        while (true)
        {
            // A notification after this point wakes the wait below, whatever the reads find.
            subscription.Reset();
            var run = await AuthorizeAsync(request.RunId, cancellationToken);
            AgentRunResetReason? reset = cursor is not { } after ? null
                : gap ? AgentRunResetReason.Gap
                : after < run.ReplayFloor ? AgentRunResetReason.BelowReplayFloor
                : after > run.LastEventSequence ? AgentRunResetReason.AheadOfJournal
                : run.LastEventSequence - after > options.MaximumBehind ? AgentRunResetReason.TooFarBehind : null;
            if (cursor is null || reset is not null)
            {
                var snapshot = await RunSnapshots.ReadAsync(db, access, tenant, request.RunId, cancellationToken);
                var through = snapshot[0].Snapshot!.ThroughSequence;
                if (reset is { } reason) yield return new() { Kind = WatchAgentRunItemKind.Reset, ResetReason = reason, ThroughSequence = through };
                foreach (var frame in snapshot) yield return frame;
                if (snapshot[0].Snapshot!.Status == AiRunStatus.Terminal) yield break;
                (cursor, gap, heartbeat) = (through, false, time.GetUtcNow() + options.Heartbeat);
                continue;
            }
            if (run.Terminal && cursor == run.LastEventSequence) yield break;

            var page = cursor < run.LastEventSequence ? await PageAsync(tenant, request.RunId, cursor.Value, cancellationToken) : [];
            if (page.Count > 0)
            {
                root ??= await db.AgentInstances.AsNoTracking().Where(x => x.RunId == request.RunId && x.ParentInvocationId == null)
                    .Select(x => x.AgentInstanceId).SingleAsync(cancellationToken);
                foreach (var row in page)
                {
                    // Sequences commit in order under the run lock; a missing one was purged after the run ended.
                    if (row.Sequence != cursor + 1) { gap = true; break; }
                    yield return new()
                    {
                        Kind = WatchAgentRunItemKind.Event,
                        Event = new() { Sequence = row.Sequence, ExecutionVersion = row.ExecutionVersion, Kind = Name((AgentEventKind)row.Kind), Payload = row.Payload },
                        RootAgentInstanceId = root
                    };
                    cursor = row.Sequence;
                    if (row.Kind == (short)AgentEventKind.RunCompleted) yield break;
                }
                heartbeat = time.GetUtcNow() + options.Heartbeat;
                continue;
            }
            var now = time.GetUtcNow();
            if (now >= heartbeat)
            {
                yield return new() { Kind = WatchAgentRunItemKind.Heartbeat, LastCommittedSequence = run.LastEventSequence };
                heartbeat = time.GetUtcNow() + options.Heartbeat;
                continue;
            }
            await subscription.WaitAsync(Min(options.Poll, heartbeat - now), time, cancellationToken);
        }
    }

    // The run's actor reads its journal; any other caller learns nothing about the run, including whether it exists.
    private async Task<RunCursor> AuthorizeAsync(Guid runId, CancellationToken cancellationToken)
    {
        await access.RequireTenantAsync(TenantPermissions.ConversationsRead, cancellationToken);
        var run = await db.AgentRuns.AsNoTracking().Where(x => x.Id == runId)
            .Select(x => new RunCursor
            {
                EffectiveActorId = x.EffectiveActorId, LastEventSequence = x.LastEventSequence, ReplayFloor = x.ReplayFloor, Terminal = x.Outcome != null,
                Origin = x.Origin, CredentialReference = x.CredentialReference,
                Source = db.Conversations.Where(y => y.ConversationId == x.ConversationId).Select(y => y.Source).FirstOrDefault()
            })
            .SingleOrDefaultAsync(cancellationToken);
        var admitted = run is not null && run.EffectiveActorId == actor.ActorId && provenance.MaySee(run.Source)
            && (provenance.Installation is not { } installation
                || (run.Origin == AgentRunOrigin.Integration && run.CredentialReference == installation));
        return admitted ? run! : throw new OperationFailure(FailureCode.NotFound, "The run does not exist.");
    }

    // The stored payload text is passed on unchanged. A page ends at the page size or once its payloads reach the byte budget; it always
    // holds at least one event.
    private Task<List<EventRow>> PageAsync(Guid tenant, Guid runId, long after, CancellationToken cancellationToken) =>
        db.Database.SqlQuery<EventRow>($"""
            SELECT "Sequence", "ExecutionVersion", "Kind", "Payload" FROM (
                SELECT "Sequence", "ExecutionVersion", "Kind", "Payload", sum(octet_length("Payload")) OVER (ORDER BY "Sequence") - octet_length("Payload") AS "Before"
                FROM ai.events WHERE "TenantId" = {tenant} AND "RunId" = {runId} AND "Sequence" > {after} ORDER BY "Sequence" LIMIT {options.PageSize}) page
            WHERE "Before" < {options.PageBytes} ORDER BY "Sequence"
            """).ToListAsync(cancellationToken);

    // The payload's discriminator: state_changed, text_delta, run_completed and so on.
    private static string Name(AgentEventKind kind) => JsonNamingPolicy.SnakeCaseLower.ConvertName(kind.ToString());

    private static TimeSpan Min(TimeSpan first, TimeSpan second) => first < second ? first : second;
}
