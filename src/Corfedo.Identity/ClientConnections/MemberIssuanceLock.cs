using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.ClientConnections;

/// <summary>
/// The locks every credential issuance takes before the client registration or authorization rows: the tenant access lock in share mode,
/// then the membership row. A restriction holds the tenant access lock exclusively while it revokes and advances the credential revision,
/// so an issuance commits either before it, and is revoked by it, or after it, and is refused.
/// </summary>
public static class MemberIssuanceLock
{
    /// <summary>
    /// Takes both locks in the caller's transaction and returns the membership when the actor has product access in the workspace;
    /// null otherwise. The caller records <see cref="TenantMembership.CredentialRevision"/> on what it issues.
    /// </summary>
    public static async Task<TenantMembership?> AcquireAsync(CorfedoDbContext db, Guid tenantId, Guid actorId, CancellationToken cancellationToken) =>
        await LockAsync(db, tenantId, actorId, cancellationToken) is { RemovedAt: null, State: MembershipState.Active } member
            && await ProductAccessQueries.Members(db, tenantId, actorId).AnyAsync(cancellationToken)
            ? member : null;

    /// <summary>
    /// Takes both locks in the caller's transaction without deciding access, for an issuance that evaluates product access later in the same
    /// transaction: code and refresh exchange decide after the request's DPoP proof is consumed, so a denial still consumes it. Returns the
    /// membership, removed or not, or null when the workspace or membership does not exist.
    /// </summary>
    public static async Task<TenantMembership?> LockAsync(CorfedoDbContext db, Guid tenantId, Guid actorId, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Credential issuance requires the caller's transaction.");
        var access = await db.InScope(db.TenantAccessStates.FromSqlInterpolated($"SELECT * FROM identity.tenant_access WHERE \"TenantId\" = {tenantId} FOR SHARE"))
            .AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (access is null) return null;
        return await db.InScope(db.Memberships.FromSqlInterpolated($"SELECT * FROM identity.memberships WHERE \"TenantId\" = {tenantId} AND \"ActorId\" = {actorId} FOR UPDATE"))
            .IgnoreQueryFilters([CorfedoQueryFilters.SoftDeletion]).AsNoTracking().SingleOrDefaultAsync(cancellationToken);
    }
}
