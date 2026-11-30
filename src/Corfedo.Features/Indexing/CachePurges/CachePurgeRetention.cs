using Corfedo.Data.Context;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Indexing.CachePurges;

public sealed record RetainCachePurges;

public static class CachePurgeRetention
{
    public static readonly JobDefinition<RetainCachePurges> Definition = JobDefinition.Create<RetainCachePurges>("indexing.cache-purge-retention");
}

/// <summary>
/// Deletes cache purge feed entries older than <see cref="EngineIndexingOptions.CachePurgeRetention"/> before the run's database time,
/// except the newest entry, which carries the feed's latest sequence. Deletion is idempotent, so a superseded run needs no fence.
/// </summary>
public sealed class CachePurgeRetentionExecutor(CorfedoDbContext db, EngineIndexingOptions options) : IJobHandler<RetainCachePurges>
{
    public async ValueTask<JobDisposition> RunAsync(RetainCachePurges args, JobRun run, CancellationToken cancellationToken)
    {
        await DeleteExpiredAsync(db, options.CachePurgeRetention, cancellationToken);
        return JobResult.Completed;
    }

    internal static Task<int> DeleteExpiredAsync(CorfedoDbContext db, TimeSpan retention, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlAsync($"""
            DELETE FROM indexing.cache_purges WHERE "CreatedAt" < clock_timestamp() - {retention}
              AND "Sequence" < (SELECT max("Sequence") FROM indexing.cache_purges)
            """, cancellationToken);
}
