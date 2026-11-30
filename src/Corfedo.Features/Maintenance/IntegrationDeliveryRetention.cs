using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Maintenance;

public sealed record RetainIntegrationDeliveries;

/// <summary>
/// Fixed bounds of integration delivery retention, not configured: the age of retained deliveries and the rows deleted per transaction.
/// </summary>
public sealed record IntegrationDeliveryRetentionLimits
{
    public TimeSpan Retention { get; init; } = TimeSpan.FromDays(30);
    public int BatchSize { get; init; } = 1000;
}

public static class IntegrationDeliveryRetention
{
    public static readonly JobDefinition<RetainIntegrationDeliveries> Definition = JobDefinition.Create<RetainIntegrationDeliveries>("maintenance.integration-delivery-retention");
}

/// <summary>
/// Deletes the delivery health records of integrations once the retention period has passed by the run's database time, across tenants, in bounded
/// batches with one statement per batch: inbound requests whose processing is neither due nor leased, with why they were not answered, by when they
/// were received, private replies by when they were posted, the claims of sends made at most once by when they started, and deliveries that ended
/// by their last change, with their provider records and uploads.
/// Open deliveries are kept. A delivery ends after its request was received, so a request still listed in delivery health keeps its delivery.
/// Deletion is idempotent, so a superseded run needs no fence.
/// </summary>
public sealed class IntegrationDeliveryRetentionExecutor(CorfedoDbContext db, IntegrationDeliveryRetentionLimits options) : IJobHandler<RetainIntegrationDeliveries>
{
    public async ValueTask<JobDisposition> RunAsync(RetainIntegrationDeliveries args, JobRun run, CancellationToken cancellationToken)
    {
        var cutoff = await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() - {options.Retention} AS \"Value\"").SingleAsync(cancellationToken);
        await DeleteBeforeAsync(db, cutoff, options.BatchSize, cancellationToken);
        return JobResult.Completed;
    }

    // Records at the cutoff are kept.
    internal static async Task DeleteBeforeAsync(CorfedoDbContext db, DateTimeOffset cutoff, int batchSize, CancellationToken ct)
    {
        while (await db.Database.ExecuteSqlAsync($"""
            DELETE FROM channels.integration_deliveries WHERE "RunId" IN (SELECT "RunId" FROM channels.integration_deliveries
                WHERE "State" <> {(int)IntegrationDeliveryState.Open} AND "UpdatedAt" < {cutoff} LIMIT {batchSize})
            """, ct) == batchSize) { }
        while (await db.Database.ExecuteSqlAsync($"""
            DELETE FROM channels.integration_inbound_replies WHERE "InboundId" IN (SELECT "InboundId" FROM channels.integration_inbound_replies
                WHERE "CreatedAt" < {cutoff} LIMIT {batchSize})
            """, ct) == batchSize) { }
        while (await db.Database.ExecuteSqlAsync($"""
            DELETE FROM channels.integration_sends WHERE ("OwnerId", "Step") IN (SELECT "OwnerId", "Step" FROM channels.integration_sends
                WHERE "StartedAt" < {cutoff} LIMIT {batchSize})
            """, ct) == batchSize) { }
        while (await db.Database.ExecuteSqlAsync($"""
            DELETE FROM channels.integration_inbound_records WHERE "InboundId" IN (SELECT "InboundId" FROM channels.integration_inbound_records
                WHERE "ReceivedAt" < {cutoff} AND "DueAt" IS NULL AND "LeaseExpiresAt" IS NULL LIMIT {batchSize})
            """, ct) == batchSize) { }
    }
}
