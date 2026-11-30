using System.Data;
using Corfedo.Ai.Conversations;
using Corfedo.Ai.Runs.Tools;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Ai;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Journal;

/// <summary>
/// Reads a run's snapshot in one short repeatable-read transaction, so its state, text, tool calls and waits all reflect the same last
/// sequence. The root agent's text is the committed text of its completed steps and, while the run is open, the streamed text of the step
/// in progress since the root's latest attempt started; text deltas of earlier attempts are superseded. An ended run's snapshot carries its
/// completion.
/// </summary>
internal static class RunSnapshots
{
    public static async Task<IReadOnlyList<WatchAgentRunItem>> ReadAsync(CorfedoDbContext db, IApplicationAccess access, Guid tenant, Guid runId,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var run = await db.AgentRuns.AsNoTracking().Where(x => x.Id == runId).Select(x => new { x.LastEventSequence, x.Outcome, x.FailureCategory })
            .SingleAsync(cancellationToken);
        var through = run.LastEventSequence;
        var root = await db.AgentInstances.AsNoTracking().Where(x => x.RunId == runId && x.ParentInvocationId == null).Select(x => x.AgentInstanceId)
            .SingleAsync(cancellationToken);
        var state = (RunStateChangedEvent)await db.AgentStreamEvents.AsNoTracking()
            .Where(x => x.RunId == runId && x.Kind == AgentEventKind.StateChanged && x.Sequence <= through).OrderByDescending(x => x.Sequence)
            .Select(x => x.Payload).FirstAsync(cancellationToken);

        var committed = await db.AgentTranscript.AsNoTracking().OfType<TranscriptAssistantText>()
            .Where(x => x.AgentInstanceId == root && x.StepNumber > 0 && x.Text.Length > 0).OrderBy(x => x.Ordinal).Select(x => new { x.StepNumber, x.Text })
            .ToListAsync(cancellationToken);
        var texts = committed.GroupBy(x => x.StepNumber).Select(x => (Step: x.Key, Text: string.Concat(x.Select(y => y.Text)))).ToList();
        var completedStep = await db.AgentTranscript.AsNoTracking().Where(x => x.AgentInstanceId == root).MaxAsync(x => (int?)x.StepNumber, cancellationToken) ?? 0;
        IReadOnlyList<AiRunTool> tools = [];
        List<AgentRunOpenWait> waits = [];
        if (run.Outcome is null)
        {
            var current = await db.Database.SqlQuery<string>($"""
                SELECT "Payload" AS "Value" FROM ai.events
                WHERE "TenantId" = {tenant} AND "RunId" = {runId} AND "Kind" = {(short)AgentEventKind.TextDelta} AND "Sequence" <= {through}
                    AND ("Payload"::jsonb ->> 'stepNumber')::int > {completedStep}
                    AND "Sequence" > coalesce((SELECT max("Sequence") FROM ai.events
                        WHERE "TenantId" = {tenant} AND "RunId" = {runId} AND "Kind" = {(short)AgentEventKind.AttemptStarted}
                            AND "Payload"::jsonb ->> 'agentInstanceId' = {root.ToString()}), 0)
                ORDER BY "Sequence"
                """).ToListAsync(cancellationToken);
            texts.AddRange(current.Select(x => (TextDeltaEvent)AgentEventPayloads.Deserialize(x)).GroupBy(x => x.StepNumber)
                .Select(x => (Step: x.Key, Text: string.Concat(x.Select(y => y.Text)))));
            tools = [.. (await RunToolCalls.ReadAsync(db, [runId], cancellationToken))[runId]];
            waits = await (from wait in db.AgentWaits.AsNoTracking()
                           where wait.RunId == runId && wait.State == AgentWaitState.Open
                           join call in db.AgentTranscript.AsNoTracking().OfType<TranscriptToolCall>() on wait.ToolInvocationId equals call.ToolInvocationId into calls
                           from call in calls.DefaultIfEmpty()
                           orderby wait.CreatedAt, call.Ordinal, wait.WaitId
                           select new AgentRunOpenWait
                           {
                               ToolInvocationId = wait.ToolInvocationId, AgentInstanceId = wait.AgentInstanceId, Deadline = wait.Deadline,
                               Kind = wait is ClientToolWait ? AiWaitKind.ClientTool : AiWaitKind.Subagent,
                               ChildInstanceId = wait is SubagentWait ? (Guid?)((SubagentWait)wait).ChildInstanceId : null,
                               Name = wait is ClientToolWait ? call.ToolName : null, Arguments = wait is ClientToolWait ? call.Arguments : null
                           }).ToListAsync(cancellationToken);
        }
        var completion = run.Outcome is null ? null : (await RunCompletions.ReadAsync(db, access, [runId], cancellationToken))[runId];
        await transaction.CommitAsync(cancellationToken);

        List<WatchAgentRunItem> frames =
        [
            new()
            {
                Kind = WatchAgentRunItemKind.Snapshot, Snapshot = new()
                {
                    ThroughSequence = through, Status = run.Outcome is null ? (AiRunStatus)state.Status : AiRunStatus.Terminal,
                    Outcome = (AiRunOutcome?)run.Outcome, FailureCategory = run.FailureCategory, RootAgentInstanceId = root, Tools = tools, OpenWaits = waits,
                    CompletedStepNumber = completedStep, Completion = completion
                }
            }
        ];
        foreach (var (step, text) in texts)
            for (var offset = 0; offset < text.Length;)
            {
                var length = Math.Min(TextDeltaEvent.MaximumLength, text.Length - offset);
                // A surrogate pair stays within one frame.
                if (offset + length < text.Length && char.IsHighSurrogate(text[offset + length - 1])) length--;
                frames.Add(new() { Kind = WatchAgentRunItemKind.SnapshotText, Text = new() { StepNumber = step, Text = text.Substring(offset, length) } });
                offset += length;
            }
        frames.Add(new() { Kind = WatchAgentRunItemKind.SnapshotEnd, ThroughSequence = through });
        return frames;
    }
}
