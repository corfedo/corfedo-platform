using System.Text.Json;
using Corfedo.Ai.Runs.Tools;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;
using Corfedo.Work;

namespace Corfedo.Ai.Runs;

/// <summary>
/// Wait transitions shared by AI API and the executor. A wait resolves once, by a conditional update from open; its result enters the
/// waiting instance's transcript, and the resolution of an awaiting instance's last open wait makes it runnable and due. Callers hold the
/// run row lock, then lock instances.
/// </summary>
internal static class RunWaits
{
    public const string SubagentFailed = "subagent_failed", SubagentTimedOut = "subagent_timed_out", ClientUnresponsive = "client_unresponsive",
        ClientError = "client_error", Cancelled = "cancelled";

    /// <summary>A turn whose waits resolve after longer than this is continued with a runtime note of the elapsed time.</summary>
    public static readonly TimeSpan ElapsedNotice = TimeSpan.FromMinutes(10);

    // The most characters of a timed-out subagent's last text its parent receives.
    private const int PartialAnswerLength = 4000;

    private sealed class ResolvedWait
    {
        public Guid AgentInstanceId { get; set; }
        public Guid ToolInvocationId { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public short Kind { get; set; }
    }

    private sealed class SubtreeInstance
    {
        public Guid AgentInstanceId { get; set; }
        public bool Running { get; set; }
    }

    private sealed class CancelledWait
    {
        public Guid AgentInstanceId { get; set; }
        public Guid ToolInvocationId { get; set; }
        public DateTimeOffset StartedAt { get; set; }
        public short Kind { get; set; }
    }

    private sealed class WaitingInstance
    {
        public AgentInstanceState State { get; set; }
        public int StepNumber { get; set; }
        public DateTimeOffset StartedAt { get; set; }
    }

    private static readonly int[] Unfinished = [(int)AgentInstanceState.Runnable, (int)AgentInstanceState.Running, (int)AgentInstanceState.Awaiting];

    /// <summary>
    /// Resolves an open wait with its outcome and the result the model receives. An unfinished waiting instance gets the result in its
    /// transcript; an awaiting one whose last open wait this was becomes runnable and is dispatched, after a runtime note when the wait took
    /// longer than <see cref="ElapsedNotice"/>. Returns false when the wait was not open.
    /// </summary>
    public static async Task<bool> ResolveAsync(CorfedoDbContext db, AgentRunWork work, Guid tenant, Guid run, Guid wait, AgentWaitOutcome outcome,
        string content, string? errorCode, DateTimeOffset now, CancellationToken cancellationToken, string? clientResult = null, byte[]? resultHash = null)
    {
        var resolved = (await db.Database.SqlQuery<ResolvedWait>($"""
            UPDATE ai.waits SET "State" = {(int)AgentWaitState.Resolved}, "Outcome" = {(int)outcome}, "ResolvedAt" = clock_timestamp(), "Result" = {clientResult},
                "ResultHash" = {resultHash}
            WHERE "TenantId" = {tenant} AND "RunId" = {run} AND "WaitId" = {wait} AND "State" = {(int)AgentWaitState.Open}
            RETURNING "AgentInstanceId", "ToolInvocationId", "CreatedAt", "Kind"
            """).ToListAsync(cancellationToken)).SingleOrDefault();
        if (resolved is null) return false;
        var instance = (await db.Database.SqlQuery<WaitingInstance>($"""
            SELECT i."State", t."StepNumber", t."StartedAt" FROM ai.agent_instances i
            JOIN ai.tool_invocations t ON t."TenantId" = i."TenantId" AND t."ToolInvocationId" = {resolved.ToolInvocationId}
            WHERE i."TenantId" = {tenant} AND i."AgentInstanceId" = {resolved.AgentInstanceId} FOR UPDATE OF i
            """).ToListAsync(cancellationToken)).Single();
        List<AgentEventPayload> events = [];
        if (Unfinished.Contains((int)instance.State))
        {
            var ordinal = await NextOrdinalAsync(db, resolved.AgentInstanceId, cancellationToken);
            db.AgentTranscript.Add(new TranscriptToolResult
            {
                TenantId = tenant, RunId = run, AgentInstanceId = resolved.AgentInstanceId, Ordinal = ordinal, StepNumber = instance.StepNumber,
                ToolInvocationId = resolved.ToolInvocationId, Content = content, IsError = errorCode is not null, CreatedAt = now
            });
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE ai.tool_invocations SET "State" = {(int)(errorCode is null ? ToolInvocationState.Completed : ToolInvocationState.Failed)},
                    "ErrorCode" = {errorCode}, "CompletedAt" = {now}
                WHERE "TenantId" = {tenant} AND "ToolInvocationId" = {resolved.ToolInvocationId} AND "State" = {(int)ToolInvocationState.Started}
                """, cancellationToken);
            events.Add(new ToolCompletedEvent
            {
                AgentInstanceId = resolved.AgentInstanceId, ToolInvocationId = resolved.ToolInvocationId, ErrorCode = errorCode,
                DurationMilliseconds = (long)(now - instance.StartedAt).TotalMilliseconds, Client = resolved.Kind == ClientKind
            });
            await db.SaveChangesAsync(cancellationToken);
            if (instance.State == AgentInstanceState.Awaiting && !await AnyOpenAsync(db, tenant, resolved.AgentInstanceId, cancellationToken))
            {
                if (now - resolved.CreatedAt > ElapsedNotice)
                {
                    db.AgentTranscript.Add(new TranscriptRuntimeNote
                    {
                        TenantId = tenant, RunId = run, AgentInstanceId = resolved.AgentInstanceId, Ordinal = ordinal + 1, StepNumber = instance.StepNumber,
                        Text = $"<runtime_note>The results above arrived {Minutes(now - resolved.CreatedAt)} after the calls; repositories may have changed meanwhile.</runtime_note>",
                        CreatedAt = now
                    });
                    await db.SaveChangesAsync(cancellationToken);
                }
                await DispatchAsync(db, work, tenant, resolved.AgentInstanceId, cancellationToken);
            }
        }
        if (resolved.Kind == ClientKind && !await AnyOpenClientAsync(db, tenant, run, cancellationToken))
            events.Add(new RunStateChangedEvent { Status = AgentRunStatus.Running });
        await RunTransitions.AppendAsync(db, work, tenant, run, 0, events, now, cancellationToken);
        return true;
    }

    /// <summary>Resolves the wait of the parent that delegated to <paramref name="child"/>.</summary>
    public static async Task ResolveParentAsync(CorfedoDbContext db, AgentRunWork work, Guid tenant, Guid run, Guid child, AgentWaitOutcome outcome,
        string content, string? errorCode, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var wait = (await db.Database.SqlQuery<Guid>($"""
            SELECT "WaitId" AS "Value" FROM ai.waits WHERE "TenantId" = {tenant} AND "RunId" = {run} AND "Kind" = {SubagentKind} AND "ChildInstanceId" = {child}
            """).ToListAsync(cancellationToken)).Single();
        await ResolveAsync(db, work, tenant, run, wait, outcome, content, errorCode, now, cancellationToken);
    }

    /// <summary>
    /// The result a parent receives from a subagent that completed, ending with the conversation files the subagent and its own subagents
    /// wrote, by path and the last version they wrote.
    /// </summary>
    public static string SubagentAnswer(string answer, AgentRunOutcome outcome, IReadOnlyList<(string Path, int Version)> files) =>
        JsonSerializer.Serialize(new SubagentResult
        {
            Answer = answer, Outcome = outcome switch
            {
                AgentRunOutcome.CompletedBudgetLimited => "completed_budget_limited",
                AgentRunOutcome.CompletedTruncated => "completed_truncated",
                _ => "completed"
            },
            FilesWritten = files.Count == 0 ? null : string.Join(", ", files.Select(x => FormattableString.Invariant($"{x.Path} v{x.Version}")))
        }, ToolResults.Json);

    public static string SubagentFailure(string? category) =>
        ToolResults.Failure(SubagentFailed, $"The subagent failed ({category ?? "failed"}); its task was not completed.");

    /// <summary>
    /// Expires a subagent wait: the child's subtree is cancelled and the parent receives <c>subagent_timed_out</c> with the child's last
    /// committed text, truncated.
    /// </summary>
    public static async Task TimeOutSubagentAsync(CorfedoDbContext db, AgentRunWork work, Guid tenant, Guid run, Guid wait, Guid child,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        // A forked child's transcript starts with its parent's entries, up to its task; only text after the task is its own.
        var task = await db.AgentTranscript.OfType<TranscriptUserInput>().Where(x => x.AgentInstanceId == child && x.StepNumber == 0)
            .MaxAsync(x => (int?)x.Ordinal, cancellationToken) ?? 0;
        var text = await db.AgentTranscript.OfType<TranscriptAssistantText>().Where(x => x.AgentInstanceId == child && x.Ordinal > task)
            .OrderByDescending(x => x.Ordinal).Select(x => x.Text).FirstOrDefaultAsync(cancellationToken);
        await CancelSubtreeAsync(db, work, tenant, run, child, includeTop: true, now, cancellationToken);
        var partial = text is null ? null : text.Length <= PartialAnswerLength ? text
            : text[..(char.IsHighSurrogate(text[PartialAnswerLength - 1]) ? PartialAnswerLength - 1 : PartialAnswerLength)] + "…";
        await ResolveAsync(db, work, tenant, run, wait, AgentWaitOutcome.TimedOut,
            ToolResults.Failure(SubagentTimedOut, "The subagent did not finish in time and was cancelled.", partialAnswer: partial), SubagentTimedOut, now,
            cancellationToken);
    }

    /// <summary>
    /// Cancels the instances below <paramref name="top"/>, and <paramref name="top"/> itself with <paramref name="includeTop"/>, and resolves
    /// the open waits of all of them as cancelled: each waiting tool call fails with <c>cancelled</c> and is journaled as completed. A run whose
    /// last open client wait this resolves is running again. The caller holds the run lock; the subtree is locked in ascending ID order.
    /// </summary>
    public static async Task CancelSubtreeAsync(CorfedoDbContext db, AgentRunWork work, Guid tenant, Guid run, Guid top, bool includeTop,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var subtree = await db.Database.SqlQuery<SubtreeInstance>($"""
            WITH RECURSIVE tree AS (
                SELECT "AgentInstanceId" FROM ai.agent_instances WHERE "TenantId" = {tenant} AND "AgentInstanceId" = {top}
                UNION ALL
                SELECT i."AgentInstanceId" FROM ai.agent_instances i JOIN tree ON i."TenantId" = {tenant} AND i."ParentInstanceId" = tree."AgentInstanceId")
            SELECT i."AgentInstanceId", i."State" = {(int)AgentInstanceState.Running} AS "Running" FROM ai.agent_instances i JOIN tree USING ("AgentInstanceId")
            WHERE i."TenantId" = {tenant} ORDER BY i."AgentInstanceId" FOR UPDATE OF i
            """).ToArrayAsync(cancellationToken);
        var ended = subtree.Where(x => includeTop || x.AgentInstanceId != top).ToArray();
        foreach (var instance in ended)
            await RunTransitions.EndInstanceAsync(db, tenant, run, instance.AgentInstanceId, AgentInstanceState.Cancelled, null, now, cancellationToken);
        // A caller that keeps the top instance holds its lease; the holders of the cancelled instances are asked to stop.
        await work.StopAsync(db, tenant, [.. ended.Select(x => x.AgentInstanceId)], [.. ended.Where(x => x.Running).Select(x => x.AgentInstanceId)],
            cancellationToken);
        Guid[] ids = [.. subtree.Select(x => x.AgentInstanceId)];
        var cancelled = await db.Database.SqlQuery<CancelledWait>($"""
            WITH resolved AS (
                UPDATE ai.waits SET "State" = {(int)AgentWaitState.Resolved}, "Outcome" = {(int)AgentWaitOutcome.Cancelled}, "ResolvedAt" = clock_timestamp()
                WHERE "TenantId" = {tenant} AND "AgentInstanceId" = ANY({ids}) AND "State" = {(int)AgentWaitState.Open}
                RETURNING "AgentInstanceId", "ToolInvocationId", "Kind"),
            failed AS (
                UPDATE ai.tool_invocations t SET "State" = {(int)ToolInvocationState.Failed}, "ErrorCode" = {Cancelled}, "CompletedAt" = {now}
                FROM resolved WHERE t."TenantId" = {tenant} AND t."ToolInvocationId" = resolved."ToolInvocationId" AND t."State" = {(int)ToolInvocationState.Started})
            SELECT resolved."AgentInstanceId", resolved."ToolInvocationId", t."StartedAt", resolved."Kind" FROM resolved
            JOIN ai.tool_invocations t ON t."TenantId" = {tenant} AND t."ToolInvocationId" = resolved."ToolInvocationId"
            ORDER BY t."StartedAt", resolved."ToolInvocationId"
            """).ToListAsync(cancellationToken);
        List<AgentEventPayload> events = [.. cancelled.Select(x => new ToolCompletedEvent
        {
            AgentInstanceId = x.AgentInstanceId, ToolInvocationId = x.ToolInvocationId, ErrorCode = Cancelled,
            DurationMilliseconds = (long)(now - x.StartedAt).TotalMilliseconds, Client = x.Kind == ClientKind
        })];
        if (cancelled.Any(x => x.Kind == ClientKind) && !await AnyOpenClientAsync(db, tenant, run, cancellationToken))
            events.Add(new RunStateChangedEvent { Status = AgentRunStatus.Running });
        await RunTransitions.AppendAsync(db, work, tenant, run, 0, events, now, cancellationToken);
    }

    /// <summary>Resolves every open wait of the run as cancelled; their instances end with the run.</summary>
    public static Task CancelOpenAsync(CorfedoDbContext db, Guid tenant, Guid run, DateTimeOffset now, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ai.waits SET "State" = {(int)AgentWaitState.Resolved}, "Outcome" = {(int)AgentWaitOutcome.Cancelled}, "ResolvedAt" = {now}
            WHERE "TenantId" = {tenant} AND "RunId" = {run} AND "State" = {(int)AgentWaitState.Open}
            """, cancellationToken);

    /// <summary>
    /// Whether the run's client is unresponsive: a client tool wait of the run expired and the client has not since submitted an accepted
    /// result.
    /// </summary>
    public static async Task<bool> ClientUnresponsiveAsync(CorfedoDbContext db, Guid tenant, Guid run, CancellationToken cancellationToken) =>
        (await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT 1 FROM ai.waits expired WHERE expired."TenantId" = {tenant} AND expired."RunId" = {run} AND expired."Kind" = {ClientKind}
                    AND expired."Outcome" = {(int)AgentWaitOutcome.TimedOut}
                    AND NOT EXISTS (SELECT 1 FROM ai.waits accepted WHERE accepted."TenantId" = {tenant} AND accepted."RunId" = {run}
                        AND accepted."Kind" = {ClientKind} AND accepted."Outcome" = {(int)AgentWaitOutcome.Result} AND accepted."ResolvedAt" > expired."ResolvedAt")
            ) AS "Value"
            """).ToListAsync(cancellationToken)).Single();

    public static async Task<bool> AnyOpenClientAsync(CorfedoDbContext db, Guid tenant, Guid run, CancellationToken cancellationToken) =>
        await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT 1 FROM ai.waits WHERE "TenantId" = {tenant} AND "RunId" = {run} AND "Kind" = {ClientKind} AND "State" = {(int)AgentWaitState.Open}) AS "Value"
            """).SingleAsync(cancellationToken);

    public static async Task<bool> AnyOpenAsync(CorfedoDbContext db, Guid tenant, Guid instance, CancellationToken cancellationToken) =>
        await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT 1 FROM ai.waits WHERE "TenantId" = {tenant} AND "AgentInstanceId" = {instance} AND "State" = {(int)AgentWaitState.Open}) AS "Value"
            """).SingleAsync(cancellationToken);

    /// <summary>Makes an awaiting instance runnable and due now; the dispatch does not count as a recovery.</summary>
    public static async Task DispatchAsync(CorfedoDbContext db, AgentRunWork work, Guid tenant, Guid instance, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ai.agent_instances SET "State" = {(int)AgentInstanceState.Runnable} WHERE "TenantId" = {tenant} AND "AgentInstanceId" = {instance}
            """, cancellationToken);
        await work.ScheduleAsync(db, instance, Due.Now, cancellationToken);
    }

    public static async Task<int> NextOrdinalAsync(CorfedoDbContext db, Guid instance, CancellationToken cancellationToken) =>
        (await db.AgentTranscript.Where(x => x.AgentInstanceId == instance).MaxAsync(x => (int?)x.Ordinal, cancellationToken) ?? 0) + 1;

    // Discriminators of the waits table.
    public const short SubagentKind = 0, ClientKind = 1;

    private static string Minutes(TimeSpan elapsed) => elapsed.TotalHours >= 2 ? $"{(int)elapsed.TotalHours} hours" : $"{(int)elapsed.TotalMinutes} minutes";

    private sealed record SubagentResult
    {
        public required string Answer { get; init; }
        public required string Outcome { get; init; }
        public string? FilesWritten { get; init; }
    }
}
