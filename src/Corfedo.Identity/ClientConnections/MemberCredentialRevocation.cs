using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using Corfedo.Identity.ApiKeys;

namespace Corfedo.Identity.ClientConnections;

/// <summary>Why a member's credentials in a workspace are revoked: removal, local suspension or deactivation by the managing directory.</summary>
public enum MemberRestriction { Removed, Suspended, DirectoryDeactivated, DirectoryNotProvisioned }

/// <summary>
/// Revokes a member's credentials in one workspace: personal API keys, interactive client connections and browser sessions created on the
/// workspace's host. They stay as revoked rows, each audited with the restriction as its cause, and the membership's credential revision
/// advances, so a credential issued while the restriction lasts is unusable after it. Consents, grants, roles, group memberships, saved
/// contexts and history are kept, and the actor and other workspaces are unchanged. The caller owns the transaction and the tenant access
/// lock, and records the member's access change, which announces the revision.
/// </summary>
public sealed class MemberCredentialRevocation(CorfedoDbContext db, IOpenIddictApplicationManager applications, ClientConnectionRevocation revocation,
    AuditLog audit, TimeProvider time)
{
    public async Task<RevokedCredentials> RevokeAsync(TenantMembership member, AuditSource source, MemberRestriction restriction,
        CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("Member credential revocation requires the caller's transaction.");
        var (tenantId, actorId) = (member.TenantId, member.ActorId);
        member.AdvanceCredentialRevision();
        var (connectionCause, sessionCause) = restriction switch
        {
            MemberRestriction.Removed => (ConnectionRevocationCause.MemberRemoved, SessionRevocationCause.MemberRemoved),
            MemberRestriction.Suspended => (ConnectionRevocationCause.MembershipSuspended, SessionRevocationCause.MembershipSuspended),
            MemberRestriction.DirectoryDeactivated => (ConnectionRevocationCause.DirectoryDeactivated, SessionRevocationCause.DirectoryDeactivated),
            MemberRestriction.DirectoryNotProvisioned => (ConnectionRevocationCause.DirectoryNotProvisioned, SessionRevocationCause.DirectoryNotProvisioned),
            _ => throw new ArgumentOutOfRangeException(nameof(restriction))
        };
        var apiKeys = await ApiKeyProvisioning.RevokeActorKeysAsync(db, applications, revocation, tenantId, actorId, source, connectionCause, cancellationToken);
        var interactive = await db.ClientConnectionsInScope().AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ActorId == actorId && x.Kind == ClientConnectionKind.Interactive)
            .OrderBy(x => x.AuthorizationId).Select(x => x.ClientConnectionId).ToArrayAsync(cancellationToken);
        var connections = 0;
        foreach (var id in interactive)
            if (await revocation.LockAsync(id, cancellationToken) is { } connection
                && await revocation.RevokeLockedAsync(connection, source, connectionCause, cancellationToken))
                connections++;
        var now = time.GetUtcNow();
        var sessions = await db.AuthenticationSessions.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess])
            .Where(x => x.TenantId == tenantId && x.ActorId == actorId && x.RevokedAt == null && x.ExpiresAt > now).ToListAsync(cancellationToken);
        foreach (var session in sessions)
        {
            session.RevokedAt = now;
            session.Revision = checked(session.Revision + 1);
            ChangeFeed.Record(db, ChangeKind.SessionSecurity, null, session.SessionId, session.Revision);
            audit.Append(db, source.ForTenant(tenantId), AuditActions.SessionRevoked
                .For(AuditRef.Session(session.SessionId), new() { Cause = sessionCause })
                .With(AuditReferenceRole.Owner, AuditRef.Actor(actorId)).WithTime(now));
        }
        return new() { ApiKeys = apiKeys, InteractiveConnections = connections, Sessions = sessions.Count };
    }
}

public sealed record RevokedCredentials
{
    public required int ApiKeys { get; init; }
    public required int InteractiveConnections { get; init; }
    public required int Sessions { get; init; }
}
