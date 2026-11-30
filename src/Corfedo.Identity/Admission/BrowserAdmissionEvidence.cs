using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Execution;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.Admission;

/// <summary>
/// Reads the admission input of a Browser or Issuer invocation from the session it carries: the invocation's credential reference is the
/// session, which must be the caller's unrevoked, unexpired session created for the invocation's workspace, at the credential revision of
/// the caller's membership there, removed or not (none while there is no membership). Credential references of other channels name no
/// session.
/// </summary>
internal sealed class BrowserAdmissionEvidence(CorfedoDbContext db, InvocationContext invocation, TimeProvider time) : ISessionAdmissionEvidence
{
    public async Task<SessionAdmissionEvidence?> GetAsync(CancellationToken cancellationToken)
    {
        var authority = invocation.Authority;
        if (authority.Provenance.CredentialReference is not { } sessionId) return null;
        var now = time.GetUtcNow();
        var session = await db.AuthenticationSessions.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking()
            .SingleOrDefaultAsync(x => x.SessionId == sessionId && x.ActorId == authority.ActorId && x.TenantId == authority.TenantId
                && x.RevokedAt == null && x.ExpiresAt > now, cancellationToken);
        if (session is null) return null;
        var membership = await db.InScope(db.Memberships).IgnoreQueryFilters([CorfedoQueryFilters.SoftDeletion])
            .Where(x => x.TenantId == session.TenantId && x.ActorId == session.ActorId).Select(x => (long?)x.CredentialRevision)
            .SingleOrDefaultAsync(cancellationToken);
        return session.CredentialRevision != membership ? null : new()
        {
            SessionId = session.SessionId, ConnectionId = session.ConnectionId, IdentityRevision = session.IdentityRevision,
            CredentialRevision = session.CredentialRevision, Claims = session.AdmissionClaims.AsReadOnly(), GroupClaimValues = session.GroupClaimValues
        };
    }

    public async Task RecordCredentialRevisionAsync(SessionAdmissionEvidence session, TenantMembership member, CancellationToken cancellationToken)
    {
        if (session.CredentialRevision is not null) return;
        var row = await db.AuthenticationSessions.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess])
            .SingleAsync(x => x.SessionId == session.SessionId && x.TenantId == member.TenantId && x.ActorId == member.ActorId, cancellationToken);
        if (row.CredentialRevision is not null) return;
        row.CredentialRevision = member.CredentialRevision;
        row.Revision = checked(row.Revision + 1);
        ChangeFeed.Record(db, ChangeKind.SessionSecurity, null, row.SessionId, row.Revision);
    }
}
