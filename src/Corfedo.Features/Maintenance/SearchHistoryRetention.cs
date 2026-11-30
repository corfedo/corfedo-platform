using Corfedo.Data.Context;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Maintenance;

public sealed record RetainSearchHistory;

/// <summary>Fixed bounds of search history retention, not configured: the age of retained entries and the rows deleted per transaction.</summary>
public sealed record SearchHistoryRetentionLimits
{
    public TimeSpan Retention { get; init; } = TimeSpan.FromDays(90);
    public int BatchSize { get; init; } = 1000;
}

public static class SearchHistoryRetention
{
    public static readonly JobDefinition<RetainSearchHistory> Definition = JobDefinition.Create<RetainSearchHistory>("maintenance.search-history-retention");
}

/// <summary>
/// Deletes search history entries last submitted more than the retention period before the run's database time, across
/// tenants, in bounded batches with one statement per batch. Deletion is idempotent, so a superseded run needs no fence.
/// </summary>
public sealed class SearchHistoryRetentionExecutor(CorfedoDbContext db, SearchHistoryRetentionLimits options) : IJobHandler<RetainSearchHistory>
{
    public async ValueTask<JobDisposition> RunAsync(RetainSearchHistory args, JobRun run, CancellationToken cancellationToken)
    {
        var cutoff = await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() - {options.Retention} AS \"Value\"").SingleAsync(cancellationToken);
        await DeleteBeforeAsync(db, cutoff, options.BatchSize, cancellationToken);
        return JobResult.Completed;
    }

    // Entries submitted exactly at the cutoff are kept. The outer predicate is rechecked after a concurrent resubmission
    // commits, so an entry submitted again during the run survives.
    internal static async Task DeleteBeforeAsync(CorfedoDbContext db, DateTimeOffset cutoff, int batchSize, CancellationToken ct)
    {
        while (await db.Database.ExecuteSqlAsync($"""
            DELETE FROM catalog.search_history WHERE "LastSubmittedAt" < {cutoff} AND "EntryId" IN (
                SELECT "EntryId" FROM catalog.search_history WHERE "LastSubmittedAt" < {cutoff} ORDER BY "LastSubmittedAt" LIMIT {batchSize})
            """, ct) == batchSize) { }
    }
}
