using Corfedo.Data.Context;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access;

/// <summary>
/// Every slug a tenant stores stays its alias for the tenant's lifetime and is never reassigned. Each writer of a tenant's slug records the alias
/// in the same transaction, under the lock that serialises its slug changes.
/// </summary>
internal static class TenantSlugAliases
{
    /// <summary>
    /// Adds <paramref name="slug"/> as an alias of <paramref name="tenantId"/> unless the tenant already has it. When another tenant owns the alias,
    /// the alias key rejects the insert at save with a unique violation, which the writer reports as already existing.
    /// </summary>
    public static async Task RecordAsync(CorfedoDbContext db, Guid tenantId, string slug, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!await db.TenantSlugs.AnyAsync(x => x.TenantId == tenantId && x.Slug == slug, cancellationToken))
            db.TenantSlugs.Add(new() { Slug = slug, TenantId = tenantId, CreatedAt = now });
    }
}
