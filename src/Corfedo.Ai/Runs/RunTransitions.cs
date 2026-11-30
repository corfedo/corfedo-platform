using Corfedo.Ai.Schemas;
using Corfedo.Ai.Spending;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Corfedo.Ai.Runs;

/// <summary>The run row as seen under its lock.</summary>
internal sealed class LockedRun
{
    public bool Terminal { get; set; }
    public bool CancellationRequested { get; set; }
    public bool DeadlinePassed { get; set; }
    public int ModelCallBudget { get; set; }
    public int ModelCallsAdmitted { get; set; }
    public int FinalCallsReserved { get; set; }
    public Guid EffectiveActorId { get; set; }
    public Guid ConversationId { get; set; }
    public decimal? CostCap { get; set; }
    public decimal CostCommitted { get; set; }
    public decimal CostReserved { get; set; }

    // Instance writes of the executor require a run that is neither terminal nor cancellation-requested; a passed deadline ends it.
    public bool Open => !Terminal && !CancellationRequested && !DeadlinePassed;
}

/// <summary>
/// Short transactions over a run, its instances and its journal, shared by AI API and the executor. Lock order: the run row, then agent instances by ascending
/// ID, then waits; every transaction that changes instances or waits locks the run row for update first, so those of one run serialize. Every transaction that appends journal events locks the run row for update, allocates their sequences on it and
/// signals readers once.
/// </summary>
internal static class RunTransitions
{
    public const string RecoveryExhausted = "recovery_exhausted", StructuredOutputInvalid = "structured_output_invalid";

    /// <summary>
    /// Begins a transaction with a statement timeout and half of it as the lock timeout, so a lock wait ends first, as a transient
    /// lock-not-available failure.
    /// </summary>
    public static async Task<IDbContextTransaction> BeginAsync(CorfedoDbContext db, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var milliseconds = (long)timeout.TotalMilliseconds;
        var statement = milliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var lockWait = (milliseconds / 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT set_config('lock_timeout', {lockWait}, true), set_config('statement_timeout', {statement}, true)", cancellationToken);
        return transaction;
    }

    public static async Task<LockedRun?> LockRunAsync(CorfedoDbContext db, Guid tenant, Guid run, CancellationToken cancellationToken) =>
        (await db.Database.SqlQuery<LockedRun>($"""
            SELECT "Outcome" IS NOT NULL AS "Terminal", "CancellationRequestedAt" IS NOT NULL AS "CancellationRequested",
                "Deadline" <= clock_timestamp() AS "DeadlinePassed", "ModelCallBudget", "ModelCallsAdmitted", "FinalCallsReserved",
                "EffectiveActorId", "ConversationId", "CostCap", "CostCommitted", "CostReserved"
            FROM ai.runs WHERE "TenantId" = {tenant} AND "Id" = {run} FOR UPDATE
            """).ToListAsync(cancellationToken)).SingleOrDefault();

    /// <summary>Appends events after the run's last sequence; the caller holds the run row lock.</summary>
    public static async Task AppendAsync(CorfedoDbContext db, AgentRunWork work, Guid tenant, Guid run, long executionVersion, IReadOnlyList<AgentEventPayload> events,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (events.Count == 0) return;
        var last = (await db.Database.SqlQuery<long>($"""
            UPDATE ai.runs SET "LastEventSequence" = "LastEventSequence" + {events.Count} WHERE "TenantId" = {tenant} AND "Id" = {run}
            RETURNING "LastEventSequence" AS "Value"
            """).ToListAsync(cancellationToken)).Single();
        var sequence = last - events.Count;
        foreach (var payload in events)
            db.AgentStreamEvents.Add(new()
            {
                TenantId = tenant, RunId = run, Sequence = ++sequence, ExecutionVersion = executionVersion, Payload = payload, CreatedAt = now
            });
        // Readers wake on commit; the signal carries no output.
        await work.WakeReadersAsync(db, run, cancellationToken);
    }

    /// <summary>
    /// Settles the instances' admitted calls as interrupted. A call whose usage was never reported is charged at its estimate, because the
    /// provider may have billed it.
    /// </summary>
    public static async Task SettleInterruptedAsync(CorfedoDbContext db, Guid tenant, Guid run, Guid[] instances, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var charged = (await db.Database.SqlQuery<decimal>($"""
            WITH settled AS (
                UPDATE ai.model_calls SET "State" = {(int)ModelCallState.Interrupted}, "SettledAt" = {now}
                WHERE "TenantId" = {tenant} AND "RunId" = {run} AND "AgentInstanceId" = ANY({instances}) AND "State" = {(int)ModelCallState.Admitted}
                RETURNING "CostEstimate"),
            total AS (SELECT coalesce(sum("CostEstimate"), 0) AS amount FROM settled),
            charged AS (
                UPDATE ai.runs SET "CostReserved" = "CostReserved" - total.amount, "CostCommitted" = "CostCommitted" + total.amount
                FROM total WHERE "TenantId" = {tenant} AND "Id" = {run} AND total.amount > 0)
            SELECT amount AS "Value" FROM total
            """).ToListAsync(cancellationToken)).Single();
        await ChargeAsync(db, tenant, run, charged, now, cancellationToken);
    }

    /// <summary>
    /// Advances the tenant's and the run actor's spend counters of the current UTC month; the caller holds the run lock. Counters are locked
    /// after the run and its instances, tenant before actor.
    /// </summary>
    public static async Task ChargeAsync(CorfedoDbContext db, Guid tenant, Guid run, decimal amount, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (amount <= 0) return;
        var month = SpendingLimits.Month(now);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ai.tenant_monthly_spend ("TenantId", "Month", "Amount") VALUES ({tenant}, {month}, {amount})
            ON CONFLICT ("TenantId", "Month") DO UPDATE SET "Amount" = ai.tenant_monthly_spend."Amount" + excluded."Amount"
            """, cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ai.actor_monthly_spend ("TenantId", "ActorId", "Month", "Amount")
            SELECT "TenantId", "EffectiveActorId", {month}, {amount} FROM ai.runs WHERE "TenantId" = {tenant} AND "Id" = {run}
            ON CONFLICT ("TenantId", "ActorId", "Month") DO UPDATE SET "Amount" = ai.actor_monthly_spend."Amount" + excluded."Amount"
            """, cancellationToken);
    }

    /// <summary>Ends an instance's open attempt.</summary>
    public static Task EndAttemptAsync(CorfedoDbContext db, Guid tenant, Guid instance, AgentAttemptOutcome outcome, string? category, DateTimeOffset now,
        CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ai.attempts SET "Outcome" = {(int)outcome}, "FailureCategory" = {category}, "EndedAt" = {now}
            WHERE "TenantId" = {tenant} AND "AgentInstanceId" = {instance} AND "Outcome" IS NULL
            """, cancellationToken);

    private static readonly int[] Unfinished =
        [(int)AgentInstanceState.Runnable, (int)AgentInstanceState.Running, (int)AgentInstanceState.Awaiting];

    private sealed class UnfinishedInstance
    {
        public Guid AgentInstanceId { get; set; }
        public bool Running { get; set; }
    }

    /// <summary>
    /// Moves the run's unfinished instances (all of them, or those that are not running) to a terminal state, releases their final-call
    /// reservations, ends their attempts and settles their admitted calls; none of them is due any more, and the holders of running ones are
    /// asked to stop, except <paramref name="holder"/>, the caller's own instance, whose lease the caller ends. Returns the instances still
    /// running.
    /// </summary>
    public static async Task<Guid[]> EndUnfinishedAsync(CorfedoDbContext db, AgentRunWork work, Guid tenant, Guid run, AgentInstanceState state,
        bool includeRunning, DateTimeOffset now, CancellationToken cancellationToken, Guid? holder = null)
    {
        var unfinished = await db.Database.SqlQuery<UnfinishedInstance>($"""
            SELECT "AgentInstanceId", "State" = {(int)AgentInstanceState.Running} AS "Running" FROM ai.agent_instances
            WHERE "TenantId" = {tenant} AND "RunId" = {run} AND "State" = ANY({Unfinished})
                AND ({includeRunning} OR "State" <> {(int)AgentInstanceState.Running})
            ORDER BY "AgentInstanceId" FOR UPDATE
            """).ToArrayAsync(cancellationToken);
        var ended = unfinished.Select(x => x.AgentInstanceId).ToArray();
        if (ended.Length > 0)
        {
            await ReleaseReservationsAsync(db, tenant, run, ended, cancellationToken);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE ai.agent_instances SET "State" = {(int)state}, "CompletedAt" = {now}
                WHERE "TenantId" = {tenant} AND "AgentInstanceId" = ANY({ended})
                """, cancellationToken);
            await work.StopAsync(db, tenant, ended, [.. unfinished.Where(x => x.Running && x.AgentInstanceId != holder).Select(x => x.AgentInstanceId)],
                cancellationToken);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE ai.attempts SET "Outcome" = {(int)AttemptOutcome(state)}, "EndedAt" = {now}
                WHERE "TenantId" = {tenant} AND "AgentInstanceId" = ANY({ended}) AND "Outcome" IS NULL
                """, cancellationToken);
            await SettleInterruptedAsync(db, tenant, run, ended, now, cancellationToken);
        }
        return await RunningAsync(db, tenant, run, cancellationToken);
    }

    /// <summary>The run's running instances.</summary>
    public static async Task<Guid[]> RunningAsync(CorfedoDbContext db, Guid tenant, Guid run, CancellationToken cancellationToken) =>
        await db.Database.SqlQuery<Guid>($"""
            SELECT "AgentInstanceId" AS "Value" FROM ai.agent_instances
            WHERE "TenantId" = {tenant} AND "RunId" = {run} AND "State" = {(int)AgentInstanceState.Running}
            """).ToArrayAsync(cancellationToken);

    /// <summary>
    /// Stores the run's outcome and appends its terminal event. Instances that have not ended are cancelled, running ones included (their
    /// executors are asked to stop and find them ended at the next write), and open waits are resolved as cancelled. The caller holds the run
    /// row lock.
    /// </summary>
    public static async Task CompleteRunAsync(CorfedoDbContext db, AgentRunWork work, Guid tenant, Guid run, AgentRunOutcome outcome, string? category,
        DateTimeOffset now, CancellationToken cancellationToken, IReadOnlyList<string>? unresolvedCitations = null)
    {
        await EndUnfinishedAsync(db, work, tenant, run, AgentInstanceState.Cancelled, includeRunning: true, now, cancellationToken);
        await RunWaits.CancelOpenAsync(db, tenant, run, now, cancellationToken);
        var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ai.runs SET "Outcome" = {(int)outcome}, "FailureCategory" = {category}, "CompletedAt" = {now}, "StateRevision" = "StateRevision" + 1
            WHERE "TenantId" = {tenant} AND "Id" = {run} AND "Outcome" IS NULL
            """, cancellationToken);
        if (changed == 1)
            await AppendAsync(db, work, tenant, run, 0, [new RunCompletedEvent
            {
                Outcome = outcome, FailureCategory = category, UnresolvedCitations = unresolvedCitations ?? []
            }], now, cancellationToken);
    }

    /// <summary>
    /// Recovers an instance whose holder is gone or gave it back: settles its admitted calls as interrupted and ends its attempt, then makes it
    /// runnable, or fails it after the maximum consecutive recoveries. A release on executor shutdown does not count as a recovery. In a run
    /// with cancellation requested the instance is cancelled instead. The caller holds the run and instance locks and schedules a runnable
    /// instance. Returns the instance's consecutive recoveries when it is runnable, otherwise null.
    /// </summary>
    public static async Task<int?> RecoverAsync(CorfedoDbContext db, AgentRunWork work, Guid tenant, Guid run, Guid instance, bool root,
        bool cancellationRequested, bool counted, int maximumRecoveries, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await SettleInterruptedAsync(db, tenant, run, [instance], now, cancellationToken);
        await EndAttemptAsync(db, tenant, instance, AgentAttemptOutcome.Interrupted, null, now, cancellationToken);
        if (cancellationRequested)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE ai.agent_instances SET "State" = {(int)AgentInstanceState.Runnable} WHERE "TenantId" = {tenant} AND "AgentInstanceId" = {instance}
                """, cancellationToken);
            if ((await EndUnfinishedAsync(db, work, tenant, run, AgentInstanceState.Cancelled, includeRunning: false, now, cancellationToken)).Length == 0)
                await CompleteRunAsync(db, work, tenant, run, AgentRunOutcome.Cancelled, null, now, cancellationToken);
            return null;
        }
        var increment = counted ? 1 : 0;
        var recovered = (await db.Database.SqlQuery<int>($"""
            UPDATE ai.agent_instances SET "State" = {(int)AgentInstanceState.Runnable}, "ConsecutiveRecoveries" = "ConsecutiveRecoveries" + {increment}
            WHERE "TenantId" = {tenant} AND "AgentInstanceId" = {instance} AND "ConsecutiveRecoveries" + {increment} <= {maximumRecoveries}
            RETURNING "ConsecutiveRecoveries" AS "Value"
            """).ToListAsync(cancellationToken)).Cast<int?>().SingleOrDefault();
        if (recovered is not null) return recovered;
        await FailAsync(db, work, tenant, run, instance, root, AgentRunOutcome.RecoveryExhausted, RecoveryExhausted, now, cancellationToken);
        return null;
    }

    /// <summary>
    /// Fails an instance: the root agent fails the run, a subagent gives its parent <c>subagent_failed</c> after its own subagents are
    /// cancelled and its open waits resolved; the caller holds the run and instance locks. Spending limits and the cost cap belong to the
    /// run, so reaching them ends the run whichever instance reached them.
    /// </summary>
    public static async Task FailAsync(CorfedoDbContext db, AgentRunWork work, Guid tenant, Guid run, Guid instance, bool root,
        AgentRunOutcome outcome, string? category, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await EndInstanceAsync(db, tenant, run, instance, AgentInstanceState.Failed, category, now, cancellationToken);
        if (root || outcome is AgentRunOutcome.LimitReached or AgentRunOutcome.CostCapReached)
            await CompleteRunAsync(db, work, tenant, run, outcome, category, now, cancellationToken);
        else
        {
            await RunWaits.CancelSubtreeAsync(db, work, tenant, run, instance, includeTop: false, now, cancellationToken);
            await RunWaits.ResolveParentAsync(db, work, tenant, run, instance, AgentWaitOutcome.Failed, RunWaits.SubagentFailure(category),
                RunWaits.SubagentFailed, now, cancellationToken);
        }
    }

    /// <summary>
    /// Moves one instance to a terminal state and releases its final-call reservation. The caller holds the run and instance locks, and either
    /// holds the instance's lease, which it ends after this, or ends the instance's lease state itself (<see cref="RunWaits.CancelSubtreeAsync"/>).
    /// </summary>
    public static async Task EndInstanceAsync(CorfedoDbContext db, Guid tenant, Guid run, Guid instance, AgentInstanceState state, string? category,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        await ReleaseReservationsAsync(db, tenant, run, [instance], cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ai.agent_instances SET "State" = {(int)state}, "FailureCategory" = {category}, "CompletedAt" = {now}
            WHERE "TenantId" = {tenant} AND "AgentInstanceId" = {instance} AND "State" = ANY({Unfinished})
            """, cancellationToken);
        await EndAttemptAsync(db, tenant, instance, AttemptOutcome(state), category, now, cancellationToken);
        await SettleInterruptedAsync(db, tenant, run, [instance], now, cancellationToken);
    }

    // A deadline cancels the attempts of the instances it times out.
    private static AgentAttemptOutcome AttemptOutcome(AgentInstanceState state) => state switch
    {
        AgentInstanceState.Completed => AgentAttemptOutcome.Completed,
        AgentInstanceState.Failed => AgentAttemptOutcome.Failed,
        _ => AgentAttemptOutcome.Cancelled
    };

    /// <summary>Returns the instances' reserved final calls to the run; the caller holds the run and instance locks.</summary>
    public static Task ReleaseReservationsAsync(CorfedoDbContext db, Guid tenant, Guid run, Guid[] instances, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH released AS (
                UPDATE ai.agent_instances SET "FinalCallReserved" = false
                WHERE "TenantId" = {tenant} AND "AgentInstanceId" = ANY({instances}) AND "FinalCallReserved"
                RETURNING 1)
            UPDATE ai.runs SET "FinalCallsReserved" = "FinalCallsReserved" - (SELECT count(*) FROM released)
            WHERE "TenantId" = {tenant} AND "Id" = {run}
            """, cancellationToken);

    /// <summary>Consumes the instance's reserved final call; false when it holds none. The caller holds the run lock.</summary>
    public static async Task<bool> ConsumeReservationAsync(CorfedoDbContext db, Guid tenant, Guid run, Guid instance, CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH consumed AS (
                UPDATE ai.agent_instances SET "FinalCallReserved" = false
                WHERE "TenantId" = {tenant} AND "AgentInstanceId" = {instance} AND "FinalCallReserved"
                RETURNING 1)
            UPDATE ai.runs SET "FinalCallsReserved" = "FinalCallsReserved" - 1
            WHERE "TenantId" = {tenant} AND "Id" = {run} AND EXISTS (SELECT 1 FROM consumed)
            """, cancellationToken) == 1;

    /// <summary>
    /// Ends a run past its deadline: its unfinished instances, running ones included, time out and the run completes as deadline-limited
    /// with the root's committed answer, the text of its last step that wrote any. A run with an output schema whose answer is missing or does
    /// not conform ends as <c>structured_output_invalid</c> instead, so a completed outcome always carries a conforming answer. Cancellation
    /// takes precedence: with a cancellation request they are cancelled and the run completes as cancelled. The caller holds the run lock and
    /// has checked the deadline; an executor passes its own instance as <paramref name="holder"/>.
    /// </summary>
    public static async Task ExpireAsync(CorfedoDbContext db, AgentRunWork work, Guid tenant, Guid run, bool cancellationRequested, DateTimeOffset now,
        CancellationToken cancellationToken, Guid? holder = null)
    {
        await EndUnfinishedAsync(db, work, tenant, run, cancellationRequested ? AgentInstanceState.Cancelled : AgentInstanceState.TimedOut, includeRunning: true,
            now, cancellationToken, holder);
        if (cancellationRequested) await CompleteRunAsync(db, work, tenant, run, AgentRunOutcome.Cancelled, null, now, cancellationToken);
        else if (await ConformsAsync(db, run, cancellationToken))
            await CompleteRunAsync(db, work, tenant, run, AgentRunOutcome.CompletedDeadlineLimited, null, now, cancellationToken);
        else await CompleteRunAsync(db, work, tenant, run, AgentRunOutcome.StructuredOutputInvalid, StructuredOutputInvalid, now, cancellationToken);
    }

    // Whether the root's committed answer conforms to the run's output schema; a run without one always conforms.
    private static async Task<bool> ConformsAsync(CorfedoDbContext db, Guid run, CancellationToken cancellationToken)
    {
        var outputSchema = await db.AgentRunCompositions.AsNoTracking().Where(x => x.RunId == run).Select(x => x.OutputSchema).SingleAsync(cancellationToken);
        if (outputSchema is null) return true;
        var texts = await (from instance in db.AgentInstances.AsNoTracking()
                           join entry in db.AgentTranscript.AsNoTracking().OfType<TranscriptAssistantText>() on instance.AgentInstanceId equals entry.AgentInstanceId
                           where instance.RunId == run && instance.ParentInvocationId == null && entry.StepNumber > 0 && entry.Text.Length > 0
                           orderby entry.Ordinal
                           select new { entry.StepNumber, entry.Text }).ToListAsync(cancellationToken);
        if (texts.Count == 0) return false;
        using var schema = RunSchema.Compile(outputSchema, "The output schema");
        return schema.Errors(string.Concat(texts.Where(x => x.StepNumber == texts[^1].StepNumber).Select(x => x.Text))) is null;
    }
}
