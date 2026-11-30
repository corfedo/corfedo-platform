using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Runtime.Persistence;

/// <summary>
/// Locks a tenant's access state row for the caller's transaction and returns it; null when the tenant has no access state yet. The row is
/// read through the tenant isolation filter, so a context bound to another tenant, or to none, would match no row and lock nothing; such a
/// context is refused.
/// </summary>
public static class TenantAccessLock
{
    public static Task<TenantAccessState?> AcquireSharedAsync(CorfedoDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        RequireBound(db, tenantId);
        return db.TenantAccessStates.FromSqlInterpolated($"SELECT * FROM identity.tenant_access WHERE \"TenantId\" = {tenantId} FOR SHARE")
            .AsNoTracking().SingleOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// The shared lock without waiting: fails with PostgreSQL's lock-not-available error (55P03) while another transaction holds the row
    /// exclusively, for callers that must not wait behind it, such as a Corfedo Work expiry handler that already holds a later row.
    /// </summary>
    public static Task<TenantAccessState?> AcquireSharedWithoutWaitingAsync(CorfedoDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        RequireBound(db, tenantId);
        return db.TenantAccessStates.FromSqlInterpolated($"SELECT * FROM identity.tenant_access WHERE \"TenantId\" = {tenantId} FOR SHARE NOWAIT")
            .AsNoTracking().SingleOrDefaultAsync(cancellationToken);
    }

    public static Task<TenantAccessState?> AcquireAsync(CorfedoDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        RequireBound(db, tenantId);
        return db.TenantAccessStates.FromSqlInterpolated($"SELECT * FROM identity.tenant_access WHERE \"TenantId\" = {tenantId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
    }

    private static void RequireBound(CorfedoDbContext db, Guid tenantId)
    {
        if (db.BoundTenantId != tenantId)
            throw new InvalidOperationException("The tenant access lock needs a context bound to the locked tenant.");
    }
}
