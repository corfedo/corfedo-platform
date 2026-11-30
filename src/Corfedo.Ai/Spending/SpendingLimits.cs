using Corfedo.Contracts.Ai;
using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Spending;

/// <summary>
/// Monthly spending limits checked against committed spend. Limits are soft: concurrent runs can overshoot by their in-flight model
/// calls. Months are UTC calendar months.
/// </summary>
public static class SpendingLimits
{
    public static DateOnly Month(DateTimeOffset now) => new(now.UtcDateTime.Year, now.UtcDateTime.Month, 1);
    public static DateTimeOffset Start(DateOnly month) => new(month.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
    public static DateTimeOffset ResetsAt(DateOnly month) => Start(month.AddMonths(1));

    /// <summary>Whether the tenant has any limit, which requires every selected model to have a price.</summary>
    public static async Task<bool> EnabledAsync(CorfedoDbContext db, CancellationToken cancellationToken) =>
        await db.AiTenantSettings.AnyAsync(x => x.TenantMonthlyLimit != null || x.ActorMonthlyLimit != null, cancellationToken)
        || await db.AiActorSpendingLimits.AnyAsync(cancellationToken);

    /// <summary>The actor's effective limit: its override, otherwise the tenant's default actor limit.</summary>
    public static async Task<decimal?> ActorLimitAsync(CorfedoDbContext db, Guid actor, CancellationToken cancellationToken) =>
        await db.AiActorSpendingLimits.AsNoTracking().Where(x => x.ActorId == actor).Select(x => (decimal?)x.MonthlyLimit).SingleOrDefaultAsync(cancellationToken)
            ?? await db.AiTenantSettings.AsNoTracking().Select(x => x.ActorMonthlyLimit).SingleOrDefaultAsync(cancellationToken);

    public static async Task<decimal?> TenantLimitAsync(CorfedoDbContext db, CancellationToken cancellationToken) =>
        await db.AiTenantSettings.AsNoTracking().Select(x => x.TenantMonthlyLimit).SingleOrDefaultAsync(cancellationToken);

    public static async Task<decimal> ActorSpendAsync(CorfedoDbContext db, Guid actor, DateOnly month, CancellationToken cancellationToken) =>
        await db.AiActorMonthlySpend.AsNoTracking().Where(x => x.ActorId == actor && x.Month == month).Select(x => x.Amount).SingleOrDefaultAsync(cancellationToken);

    public static async Task<decimal> TenantSpendAsync(CorfedoDbContext db, DateOnly month, CancellationToken cancellationToken) =>
        await db.AiTenantMonthlySpend.AsNoTracking().Where(x => x.Month == month).Select(x => x.Amount).SingleOrDefaultAsync(cancellationToken);

    /// <summary>The first limit the actor or tenant has reached this month, actor first, or null when both have capacity.</summary>
    public static async Task<AiLimitScope?> ReachedAsync(CorfedoDbContext db, Guid actor, DateOnly month, CancellationToken cancellationToken)
    {
        if (await ActorLimitAsync(db, actor, cancellationToken) is { } actorLimit && await ActorSpendAsync(db, actor, month, cancellationToken) >= actorLimit)
            return AiLimitScope.Actor;
        if (await TenantLimitAsync(db, cancellationToken) is { } tenantLimit && await TenantSpendAsync(db, month, cancellationToken) >= tenantLimit)
            return AiLimitScope.Tenant;
        return null;
    }
}
