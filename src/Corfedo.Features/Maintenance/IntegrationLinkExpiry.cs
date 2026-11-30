using Corfedo.Data.Context;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Maintenance;

public sealed record ExpireIntegrationLinks;

/// <summary>Fixed bounds of integration link expiry, not configured: how long expired requests stay and the rows deleted per transaction.</summary>
public sealed record IntegrationLinkExpiryLimits
{
    /// <summary>How long expired requests stay: longer than the prompt update scheduled for their expiry may wait for the integrations
    /// role.</summary>
    public TimeSpan Retention { get; init; } = TimeSpan.FromDays(7);
    public int BatchSize { get; init; } = 1000;
}

public static class IntegrationLinkExpiry
{
    public static readonly JobDefinition<ExpireIntegrationLinks> Definition = JobDefinition.Create<ExpireIntegrationLinks>("maintenance.integration-link-expiry");
}

/// <summary>
/// Deletes link requests, with their attempts, and pending installs once the retention period has passed since they expired, by the run's
/// database time, across tenants, in bounded batches with one statement per batch. Until then the prompt update scheduled for a request's expiry
/// still reads it, used or not; afterwards nothing does, and completing a deleted attempt or pending install reports it expired as before.
/// Deletion is idempotent, so a superseded run needs no fence.
/// </summary>
public sealed class IntegrationLinkExpiryExecutor(CorfedoDbContext db, IntegrationLinkExpiryLimits options) : IJobHandler<ExpireIntegrationLinks>
{
    public async ValueTask<JobDisposition> RunAsync(ExpireIntegrationLinks args, JobRun run, CancellationToken cancellationToken)
    {
        var cutoff = await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() - {options.Retention} AS \"Value\"").SingleAsync(cancellationToken);
        await DeleteExpiredBeforeAsync(db, cutoff, options.BatchSize, cancellationToken);
        return JobResult.Completed;
    }

    // Rows that expired at the cutoff are kept; a request's attempts are deleted with it.
    internal static async Task DeleteExpiredBeforeAsync(CorfedoDbContext db, DateTimeOffset cutoff, int batchSize, CancellationToken ct)
    {
        while (await db.Database.ExecuteSqlAsync($"""
            DELETE FROM channels.integration_link_requests WHERE "RequestId" IN (SELECT "RequestId" FROM channels.integration_link_requests
                WHERE "ExpiresAt" < {cutoff} LIMIT {batchSize})
            """, ct) == batchSize) { }
        while (await db.Database.ExecuteSqlAsync($"""
            DELETE FROM channels.integration_pending_installs WHERE "PendingId" IN (SELECT "PendingId" FROM channels.integration_pending_installs
                WHERE "ExpiresAt" < {cutoff} LIMIT {batchSize})
            """, ct) == batchSize) { }
    }
}
