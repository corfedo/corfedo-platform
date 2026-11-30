using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Identity.SignIn;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.Sessions;

/// <summary>
/// The browser session and tenant sign-in rules. Snapshot admission and transactional callers read the same values and apply the same
/// rules.
/// </summary>
internal static class SessionAdmission
{
    public static bool Valid(SessionReference reference) => reference.ActorId != Guid.Empty && reference.SessionId != Guid.Empty && reference.ConnectionId != Guid.Empty;

    /// <summary>
    /// An unrevoked, unexpired session issued at its actor's current security revision, of an active user, through an enabled connection at
    /// its current identity revision, at the credential revision of the actor's membership in the session's workspace (none while there is
    /// no membership).
    /// </summary>
    public static bool Current(StoredBrowserSession session, DateTimeOffset now) =>
        session.RevokedAt is null && session.ExpiresAt > now && session.ActorSecurityRevision == session.CurrentActorSecurityRevision
        && session.ActorState == ActorState.Active && session.ActorKind == ActorKind.User && session.ConnectionEnabled
        && session.IdentityRevision == session.CurrentIdentityRevision && session.CredentialRevision == session.CurrentCredentialRevision;

    /// <summary>A current session bound to the reference's actor and connection.</summary>
    public static bool Current([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] StoredBrowserSession? session, SessionReference reference, DateTimeOffset now) =>
        session is not null && session.SessionId == reference.SessionId && session.ActorId == reference.ActorId
        && session.ConnectionId == reference.ConnectionId && Current(session, now);

    /// <summary>The tenant admits sessions of the enabled connections in its allowed set.</summary>
    public static bool Admits(TenantSignInPolicy policy, Guid connection) => policy.Connections.Any(x => x.ConnectionId == connection);

    public static CurrentSession Snapshot(StoredBrowserSession session) => new()
    {
        Reference = new() { ActorId = session.ActorId, SessionId = session.SessionId, ConnectionId = session.ConnectionId },
        ActorSecurityRevision = session.ActorSecurityRevision, SessionRevision = session.Revision, IdentityRevision = session.IdentityRevision,
        ExpiresAt = session.ExpiresAt,
        UpstreamAuthenticatedAt = session.UpstreamAuthenticatedAt, UpstreamAcr = session.UpstreamAcr, UpstreamAmr = Array.AsReadOnly(session.UpstreamAmr.ToArray())
    };

    public static CurrentSession Snapshot(AuthenticationSession session) => new()
    {
        Reference = new() { ActorId = session.ActorId, SessionId = session.SessionId, ConnectionId = session.ConnectionId },
        ActorSecurityRevision = session.ActorSecurityRevision, SessionRevision = session.Revision, IdentityRevision = session.IdentityRevision,
        ExpiresAt = session.ExpiresAt,
        UpstreamAuthenticatedAt = session.UpstreamAuthenticatedAt, UpstreamAcr = session.UpstreamAcr, UpstreamAmr = Array.AsReadOnly(session.UpstreamAmr.ToArray())
    };

    // Both compiled reads run in contexts bound to no tenant and read the session's or the requested workspace's rows by explicit predicates.
    public static readonly Func<CorfedoDbContext, Guid, CancellationToken, Task<StoredBrowserSession?>> ReadSession = CorfedoDbContext.CompileAcrossTenants(
        (CorfedoDbContext db, Guid id) =>
            from session in db.AuthenticationSessions.AsNoTracking()
            join actor in db.Actors on session.ActorId equals actor.ActorId
            join connection in db.SignInConnections on session.ConnectionId equals connection.ConnectionId
            where session.SessionId == id
            select new StoredBrowserSession
            {
                SessionId = session.SessionId, ActorId = session.ActorId, ConnectionId = session.ConnectionId, TenantId = session.TenantId, Revision = session.Revision,
                ExpiresAt = session.ExpiresAt, RevokedAt = session.RevokedAt, ActorSecurityRevision = session.ActorSecurityRevision,
                CurrentActorSecurityRevision = actor.SecurityRevision, ActorState = actor.State, ActorKind = actor.Kind,
                ConnectionEnabled = connection.State == SignInConnectionState.Enabled, IdentityRevision = session.IdentityRevision,
                CurrentIdentityRevision = connection.IdentityRevision, CredentialRevision = session.CredentialRevision,
                CurrentCredentialRevision = db.Memberships.IgnoreQueryFilters(new[] { CorfedoQueryFilters.SoftDeletion })
                    .Where(x => x.TenantId == session.TenantId && x.ActorId == session.ActorId).Select(x => (long?)x.CredentialRevision).FirstOrDefault(),
                UpstreamAuthenticatedAt = session.UpstreamAuthenticatedAt, UpstreamAcr = session.UpstreamAcr, UpstreamAmr = session.UpstreamAmr
            });

    /// <summary>Null when the tenant does not exist. Connections are the enabled ones of the allowed set, the preferred one first, then by
    /// name.</summary>
    public static readonly Func<CorfedoDbContext, Guid, CancellationToken, Task<TenantSignInPolicy?>> ReadPolicy = CorfedoDbContext.CompileAcrossTenants(
        (CorfedoDbContext db, Guid tenantId) => db.Tenants.AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .Select(x => new TenantSignInPolicy
            {
                TenantId = x.TenantId,
                Connections = (from allowed in db.TenantSignInConnections
                               join connection in db.SignInConnections
                                   on allowed.ConnectionId equals connection.ConnectionId
                               where allowed.TenantId == x.TenantId && connection.State == SignInConnectionState.Enabled
                               orderby allowed.Preferred descending, connection.Name, connection.ConnectionId
                               select new AllowedSignInConnection { ConnectionId = connection.ConnectionId, Name = connection.Name, Preferred = allowed.Preferred }).ToArray()
            }));
}
