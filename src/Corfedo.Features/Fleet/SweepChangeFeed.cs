using Corfedo.Data.Context;
using Corfedo.Runtime.Changes;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Fleet;

public sealed record SweepChangeFeed;

/// <summary>The change feed's retention sweep, every <see cref="Interval"/> across Control's replicas.</summary>
public static class ChangeFeedSweep
{
    // Part of the stored recurrence: a change takes a new definition revision.
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    public static readonly JobDefinition<SweepChangeFeed> Definition = JobDefinition.Create<SweepChangeFeed>("fleet.change-feed-sweep");
}

/// <summary>
/// Deletes change rows older than the feed's retention, by the run's database time, in batches of at most <see cref="BatchSize"/> rows until a
/// batch is not full. Every process that follows the feed reads it independently and never deletes rows, so this job is the only removal
/// path; deletion is idempotent, so a superseded run needs no fence.
/// </summary>
public sealed class SweepChangeFeedHandler(CorfedoDbContext db, ChangeFeedOptions options) : IJobHandler<SweepChangeFeed>
{
    public const int BatchSize = 10000;

    public async ValueTask<JobDisposition> RunAsync(SweepChangeFeed args, JobRun run, CancellationToken cancellationToken)
    {
        var cutoff = await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() - {options.Retention} AS \"Value\"").SingleAsync(cancellationToken);
        while (await db.ChangeFeed.Where(x => x.CreatedAt < cutoff).OrderBy(x => x.Id).Take(BatchSize).ExecuteDeleteAsync(cancellationToken) == BatchSize) { }
        return JobResult.Completed;
    }
}
