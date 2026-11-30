using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Sources.Forge;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Sources.Connections;

/// <summary>
/// Rate-limit state per budget scope and provider bucket, as the forge reports it. Every forge call records its observations here and
/// is admitted through a <see cref="ForgeBudget"/> built from these rows. Throttling is not health: a later success keeps it.
/// </summary>
public static class ForgeThrottles
{
    /// <summary>Records observations for the budget scope of a connection, in the caller's transaction.</summary>
    public static async Task RecordAsync(CorfedoDbContext db, Guid connectionId, IReadOnlyList<ForgeLimitObservation> observations,
        CancellationToken cancellationToken)
    {
        if (observations.Count == 0) return;
        var scope = await db.ForgeConnections.Where(x => x.ForgeConnectionId == connectionId).Select(x => x.BudgetScope).SingleOrDefaultAsync(cancellationToken);
        if (scope is { Length: > 0 }) await RecordAsync(db, scope, observations, cancellationToken);
    }

    public static async Task RecordAsync(CorfedoDbContext db, string scope, IReadOnlyList<ForgeLimitObservation> observations, CancellationToken cancellationToken)
    {
        // One row per bucket: the latest allowance and the furthest hard wait. Ordered upserts keep concurrent writers deadlock-free.
        foreach (var bucket in observations.GroupBy(x => x.Bucket, StringComparer.Ordinal).OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            var latest = bucket.MaxBy(x => x.ObservedAt)!;
            var blocked = bucket.Max(x => x.BlockedUntil);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO catalog.forge_throttles AS t ("BudgetScope", "Bucket", "Remaining", "Limit", "ResetAt", "BlockedUntil", "ObservedAt")
                VALUES ({scope}, {bucket.Key}, {latest.Remaining}, {latest.Limit}, {latest.ResetAt}, {blocked}, {latest.ObservedAt})
                ON CONFLICT ("BudgetScope", "Bucket") DO UPDATE SET
                    "Remaining" = CASE WHEN excluded."ObservedAt" >= t."ObservedAt" THEN excluded."Remaining" ELSE t."Remaining" END,
                    "Limit" = CASE WHEN excluded."ObservedAt" >= t."ObservedAt" THEN COALESCE(excluded."Limit", t."Limit") ELSE t."Limit" END,
                    "ResetAt" = CASE WHEN excluded."ObservedAt" >= t."ObservedAt" THEN excluded."ResetAt" ELSE t."ResetAt" END,
                    "BlockedUntil" = GREATEST(t."BlockedUntil", excluded."BlockedUntil"),
                    "ObservedAt" = GREATEST(t."ObservedAt", excluded."ObservedAt")
                """, cancellationToken);
        }
    }

    /// <summary>
    /// The admission budget of a scope: its stored rows and the consumer's reserve fraction (the sync reserve, or 0 for builds, tests
    /// and previews), decided at <paramref name="now"/>. A connection without a scope yet has an empty budget, which admits every request.
    /// </summary>
    public static async Task<ForgeBudget> BudgetAsync(CorfedoDbContext db, string scope, double reserve, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var rows = scope.Length == 0 ? [] : await db.ForgeThrottles.AsNoTracking().Where(x => x.BudgetScope == scope).ToArrayAsync(cancellationToken);
        return new(rows.Select(x => new ForgeLimitObservation { Bucket = x.Bucket, Remaining = x.Remaining, Limit = x.Limit, ResetAt = x.ResetAt,
            BlockedUntil = x.BlockedUntil, ObservedAt = x.ObservedAt }), reserve, now);
    }

    /// <summary>The failure an operation outside sync reports when the budget refused its forge request; health is not recorded.</summary>
    public static OperationFailure Refused() => ForgeFailure.Of(ForgeErrorCategory.RateLimited).Failure;
}
