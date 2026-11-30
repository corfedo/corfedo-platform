using Corfedo.Data.Context;
using Corfedo.Runtime.Audit;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Corfedo.Features.Maintenance;

public sealed record RetainAudit;

public static class AuditRetention
{
    public static readonly JobDefinition<RetainAudit> Definition = JobDefinition.Create<RetainAudit>("maintenance.audit-retention");

    /// <summary>Events, with their references, or runs handled per transaction.</summary>
    public const int BatchSize = 5_000;
}

/// <summary>
/// Applies the deployment's audit retention by the run's database time: deletes installation and tenant audit events created before the
/// cutoff with their references, and clears the network address and user agent of ended AI runs created before it. Runs and their other
/// columns stay. This job is the only writer that deletes audit rows or changes a run's captured request metadata. Without a retention it
/// does nothing. Deletion is idempotent, so a superseded run needs no fence.
/// </summary>
public sealed class AuditRetentionExecutor(CorfedoDbContext db, AuditRetentionOptions options, ILogger<AuditRetentionExecutor> logger)
    : IJobHandler<RetainAudit>
{
    public async ValueTask<JobDisposition> RunAsync(RetainAudit args, JobRun run, CancellationToken cancellationToken)
    {
        if (options.Retention is not { } retention) return JobResult.Completed;
        var cutoff = await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() - {retention} AS \"Value\"").SingleAsync(cancellationToken);
        var (events, runs) = await ApplyAsync(db, cutoff, AuditRetention.BatchSize, cancellationToken);
        logger.Applied(events, runs, cutoff);
        return JobResult.Completed;
    }

    // Rows created exactly at the cutoff are kept. Each event batch removes the references first, in the same transaction, since a
    // reference's foreign key restricts deleting its event. The existing (TenantId, CreatedAt, AuditEventId) index serves the event scan
    // by a skip scan; the partial index of runs that still carry request metadata serves the run scan.
    internal static async Task<(long Events, long Runs)> ApplyAsync(CorfedoDbContext db, DateTimeOffset cutoff, int batchSize, CancellationToken ct)
    {
        long events = 0, runs = 0;
        Guid[] batch;
        do
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            batch = await db.Database.SqlQuery<Guid>($"""
                SELECT "AuditEventId" AS "Value" FROM audit.events WHERE "CreatedAt" < {cutoff} LIMIT {batchSize}
                """).ToArrayAsync(ct);
            await db.Database.ExecuteSqlAsync($"""DELETE FROM audit.event_references WHERE "AuditEventId" = ANY({batch})""", ct);
            events += await db.Database.ExecuteSqlAsync($"""DELETE FROM audit.events WHERE "AuditEventId" = ANY({batch})""", ct);
            await transaction.CommitAsync(ct);
        }
        while (batch.Length == batchSize);
        int cleared;
        do
        {
            cleared = await db.Database.ExecuteSqlAsync($"""
                UPDATE ai.runs SET "NetworkAddress" = NULL, "UserAgent" = NULL WHERE "Id" IN (SELECT "Id" FROM ai.runs
                    WHERE ("NetworkAddress" IS NOT NULL OR "UserAgent" IS NOT NULL) AND "CreatedAt" < {cutoff} AND "Outcome" IS NOT NULL LIMIT {batchSize})
                """, ct);
            runs += cleared;
        }
        while (cleared == batchSize);
        return (events, runs);
    }
}

internal static partial class AuditRetentionLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Audit retention removed {Events} audit events and cleared the request metadata of {Runs} AI runs created before {Cutoff}.")]
    internal static partial void Applied(this ILogger logger, long events, long runs, DateTimeOffset cutoff);
}
