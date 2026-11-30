using Corfedo.Data.Context;
using Corfedo.Data.Entities.Indexing;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Indexing;

internal static class CompletionAdmission
{
    // Call only after parent/attempt locks. No caller may acquire a parent after this row.
    public static Task<CompletionCapacity> LockAsync(CorfedoDbContext db, CancellationToken ct) =>
        db.CompletionCapacities.FromSqlRaw("SELECT * FROM indexing.completion_capacity WHERE \"Id\" = 1 FOR UPDATE").AsNoTracking().SingleAsync(ct);

    /// <summary>Reserves capacity for <paramref name="attempt"/>; the caller has verified the process's storage against the installation's identity.</summary>
    public static async Task<bool> ReserveAsync(CorfedoDbContext db, IndexBuildAttempt attempt, long maximumBytes, CancellationToken ct)
    {
        var capacity = await LockAsync(db, ct);
        // Admission opens after a sweep has measured the namespace under the current configuration.
        if (capacity.ConfiguredAt is null || capacity.MeasuredAt is null || capacity.MeasuredAt < capacity.ConfiguredAt
            || maximumBytes <= 0) return false;
        var totals = await db.Database.SqlQuery<CompletionCharges>($"""
            SELECT count(*) FILTER (WHERE "CompletionCapacityHeld")::bigint AS "Outstanding",
              COALESCE(sum("StorageChargeBytes"), 0)::bigint AS "Charge"
            FROM indexing.build_attempts
            """).SingleAsync(ct);
        if (totals.Outstanding != capacity.Outstanding || totals.Charge != capacity.ChargeBytes - capacity.UnattributedBytes)
            throw new InvalidOperationException("Completion accounting mismatch; new indexing admission is closed.");
        // The installation row serializes the tenant count even with shared tenant authority locks.
        var tenantHeld = await db.IndexBuildAttempts.CountAsync(x => x.CompletionCapacityHeld, ct);
        if (capacity.Outstanding >= capacity.MaximumOutstanding || tenantHeld >= capacity.MaximumOutstandingPerTenant
            || maximumBytes > capacity.BudgetBytes - capacity.ChargeBytes) return false;
        attempt.CompletionCapacityHeld = true;
        attempt.MaximumOutputBytes = maximumBytes;
        attempt.StorageChargeBytes = maximumBytes;
        attempt.StorageState = AttemptStorageState.Retained;
        var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE indexing.completion_capacity SET "Outstanding" = "Outstanding" + 1, "ChargeBytes" = "ChargeBytes" + {maximumBytes}
            WHERE "Id" = 1
            """, ct);
        if (changed != 1) throw new InvalidOperationException("Completion capacity authority disappeared.");
        return true;
    }

    /// <summary>
    /// Releases the outstanding place of a terminal attempt. An accepted attempt is charged its declared bytes; any other
    /// assigned attempt keeps its charge until reclamation deletes its prefix. An attempt that never granted upload
    /// authority wrote nothing and is reclaimed at once.
    /// </summary>
    public static async Task ReleaseAsync(CorfedoDbContext db, IndexBuildAttempt attempt, long? acceptedBytes, CancellationToken ct)
    {
        if (!attempt.CompletionCapacityHeld) return;
        var capacity = await LockAsync(db, ct);
        var charge = acceptedBytes ?? (attempt.AssignedAt is null ? 0 : attempt.StorageChargeBytes);
        if (charge < 0 || charge > attempt.StorageChargeBytes || capacity.Outstanding <= 0 || capacity.ChargeBytes < attempt.StorageChargeBytes)
            throw new InvalidOperationException("Invalid completion accounting transition.");
        // Reviewed installation accounting mutation within the tenant's authoritative product transaction.
        var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE indexing.completion_capacity SET "Outstanding" = "Outstanding" - 1,
              "ChargeBytes" = "ChargeBytes" - {attempt.StorageChargeBytes - charge}
            WHERE "Id" = 1
            """, ct);
        if (changed != 1) throw new InvalidOperationException("Completion capacity authority disappeared.");
        attempt.CompletionCapacityHeld = false;
        attempt.StorageChargeBytes = charge;
        if (attempt.AssignedAt is null) attempt.StorageState = AttemptStorageState.Reclaimed;
    }
}

internal sealed record CompletionCharges
{
    public long Outstanding { get; init; }
    public long Charge { get; init; }
}
