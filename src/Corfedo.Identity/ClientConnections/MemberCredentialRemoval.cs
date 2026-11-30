using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.ClientConnections;

/// <summary>
/// Ends a removed member's credentials in one workspace: the credential revocation with cause <c>member_removed</c>, and the member's
/// consents there. The caller owns the transaction and the tenant access lock.
/// </summary>
public sealed class MemberCredentialRemoval(CorfedoDbContext db, MemberCredentialRevocation revocation)
{
    public async Task<RevokedCredentials> RemoveAsync(TenantMembership member, AuditSource source, CancellationToken cancellationToken)
    {
        var revoked = await revocation.RevokeAsync(member, source, MemberRestriction.Removed, cancellationToken);
        await db.ClientConsents.Where(x => x.TenantId == member.TenantId && x.ActorId == member.ActorId).ExecuteDeleteAsync(cancellationToken);
        return revoked;
    }
}
