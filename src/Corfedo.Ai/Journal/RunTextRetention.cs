using Corfedo.Ai.Runs;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;
using Corfedo.Work;

namespace Corfedo.Ai.Journal;

public sealed record RunTextRetentionCandidate
{
    public required Guid TenantId { get; init; }
    public required Guid RunId { get; init; }
}

/// <summary>Finds ended runs whose text deltas are due for purging, across tenants, at most <see cref="Limit"/> per scan.</summary>
[Operation("ai.runs.scan_text_retention", PlatformRole.AiApi)]
public sealed record ScanRunTextRetention : IInstallationOperation<RunTextRetentionCandidate[]>;

public sealed class ScanRunTextRetentionHandler(CorfedoDbContext db, RunJournalOptions options, TimeProvider time)
    : IOperationHandler<ScanRunTextRetention, RunTextRetentionCandidate[]>
{
    public const int Limit = 100;

    public async ValueTask<RunTextRetentionCandidate[]> Handle(ScanRunTextRetention request, CancellationToken cancellationToken)
    {
        var cutoff = time.GetUtcNow() - options.TextDeltaRetention;
        // Reviewed cross-tenant scan: each run is purged in its own tenant-bound invocation that rechecks its predicate.
        return [.. await db.Database.SqlQuery<RunTextRetentionCandidate>($"""
            SELECT "TenantId", "Id" AS "RunId" FROM ai.runs
            WHERE "Outcome" IS NOT NULL AND "CompletedAt" <= {cutoff} AND "ReplayFloor" < "LastEventSequence" ORDER BY "CompletedAt" LIMIT {Limit}
            """).ToListAsync(cancellationToken)];
    }
}

/// <summary>
/// Purges an ended run's text deltas once its retention has passed and raises its replay floor to its last sequence, so every earlier
/// cursor receives a reset with a snapshot built from the transcript. Returns whether the run was purged.
/// </summary>
[Operation("ai.runs.purge_text", PlatformRole.AiApi)]
public sealed record PurgeRunText : ITenantSystemOperation<bool>
{
    public required Guid TenantId { get; init; }
    public required Guid RunId { get; init; }
}

public sealed class PurgeRunTextHandler(CorfedoDbContext db, RunJournalOptions options, TimeProvider time) : IOperationHandler<PurgeRunText, bool>
{
    private static readonly TimeSpan TransactionTimeout = TimeSpan.FromSeconds(30);

    public async ValueTask<bool> Handle(PurgeRunText request, CancellationToken cancellationToken)
    {
        var (tenant, cutoff) = (request.TenantId, time.GetUtcNow() - options.TextDeltaRetention);
        await using var transaction = await RunTransitions.BeginAsync(db, TransactionTimeout, cancellationToken);
        if (await RunTransitions.LockRunAsync(db, tenant, request.RunId, cancellationToken) is not { Terminal: true }) return false;
        var raised = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ai.runs SET "ReplayFloor" = "LastEventSequence"
            WHERE "TenantId" = {tenant} AND "Id" = {request.RunId} AND "CompletedAt" <= {cutoff} AND "ReplayFloor" < "LastEventSequence"
            """, cancellationToken);
        if (raised == 0) return false;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM ai.events WHERE "TenantId" = {tenant} AND "RunId" = {request.RunId} AND "Kind" = {(short)AgentEventKind.TextDelta}
            """, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}

public sealed record PurgeRunTexts;

/// <summary>The AI API's purge of ended runs' text deltas, every <see cref="Interval"/> across its replicas.</summary>
public static class RunTextRetention
{
    // Part of the stored recurrence: a change takes a new definition revision.
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    public static readonly JobDefinition<PurgeRunTexts> Definition = JobDefinition.Create<PurgeRunTexts>("ai.run-text-retention");
}

/// <summary>Purges due text deltas of ended runs, each in its tenant; a run scans again until it has caught up.</summary>
public sealed class RunTextRetentionExecutor(Corfedo.Runtime.Execution.OperationInvoker invoker) : IJobHandler<PurgeRunTexts>
{
    public async ValueTask<JobDisposition> RunAsync(PurgeRunTexts args, JobRun run, CancellationToken cancellationToken)
    {
        // A full scan is followed by another, as long as it purged anything.
        RunTextRetentionCandidate[] candidates;
        int purged;
        do
        {
            candidates = await invoker.InvokeSystemAsync(new ScanRunTextRetention(), cancellationToken: cancellationToken);
            purged = 0;
            foreach (var candidate in candidates)
                if (await invoker.InvokeSystemAsync(new PurgeRunText { TenantId = candidate.TenantId, RunId = candidate.RunId }, cancellationToken))
                    purged++;
        }
        while (candidates.Length == ScanRunTextRetentionHandler.Limit && purged > 0);
        return JobResult.Completed;
    }
}
