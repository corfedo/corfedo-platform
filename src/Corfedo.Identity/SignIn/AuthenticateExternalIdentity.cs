using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Microsoft.EntityFrameworkCore;
using Corfedo.Identity.Sessions;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Corfedo.Data.Entities.System;

namespace Corfedo.Identity.SignIn;

internal sealed class AuthenticateExternalIdentity(CorfedoDbContext db, AuditLog audit, TimeProvider time)
{
    public async Task<CurrentSession> RunAsync(ExternalAuthentication authentication, SessionReference? link, RequestOrigin request,
        CancellationToken cancellationToken)
    {
        authentication.Validate();
        if (link is not null && !SessionAdmission.Valid(link)) throw Denied();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // The working revision that validated the token must still be current.
        var connection = await (from row in db.AcrossTenants(db.SignInConnections).AsNoTracking()
                                join working in db.AcrossTenants(db.SignInConnectionRevisions).AsNoTracking()
                                    on new { row.TenantId, row.ConnectionId, Revision = row.WorkingRevision!.Value }
                                    equals new { working.TenantId, working.ConnectionId, working.Revision }
                                where row.ConnectionId == authentication.ConnectionId && row.State == SignInConnectionState.Enabled
                                    && working.Revision == authentication.ConnectionRevision && working.Issuer == authentication.Issuer
                                select new { row.ConnectionId, row.Name, row.IdentityRevision, working.SubjectMapping, working.GroupsClaim })
                                    .SingleOrDefaultAsync(cancellationToken);
        if (connection is null || (connection.GroupsClaim is null) != (authentication.GroupClaimValues is null)) throw Denied();
        // The connection must still be one the workspace admits sessions of.
        var policy = await SessionAdmission.ReadPolicy(db, authentication.TenantId, cancellationToken);
        if (policy is null || !SessionAdmission.Admits(policy, connection.ConnectionId)
            || !await db.AcrossTenants(db.Tenants).AnyAsync(x => x.TenantId == authentication.TenantId
                && x.State == TenantState.Active, cancellationToken))
            throw Denied();
        await IdentityLocks.LockSubjectAsync(db, authentication.Issuer, connection.SubjectMapping, authentication.Subject, cancellationToken);
        var identity = await db.ExternalIdentities.SingleOrDefaultAsync(x => x.Issuer == authentication.Issuer && x.SubjectMapping == connection.SubjectMapping
            && x.Subject == authentication.Subject, cancellationToken);
        var actorId = link?.ActorId ?? identity?.ActorId;
        Actor actor;
        if (actorId is { } existing)
        {
            actor = await db.Actors.FromSqlInterpolated($"SELECT * FROM identity.actors WHERE \"ActorId\" = {existing} FOR UPDATE")
                .SingleOrDefaultAsync(cancellationToken) ?? throw Denied();
            if (actor.Kind != ActorKind.User || actor.State != ActorState.Active) throw Denied();
        }
        else
        {
            actor = new() { ActorId = Guid.NewGuid(), Kind = ActorKind.User };
            db.Actors.Add(actor);
        }
        var now = time.GetUtcNow();
        if (link is not null)
        {
            var linked = await SessionAdmission.ReadSession(db, link.SessionId, cancellationToken);
            if (!SessionAdmission.Current(linked, link, now) || linked.TenantId != authentication.TenantId) throw Denied();
            if (identity is not null && identity.ActorId != actor.ActorId)
                throw new OperationFailure(FailureCode.Conflict, "External identity is already linked to another actor.");
        }
        if (identity is null)
        {
            identity = new() { Issuer = authentication.Issuer, SubjectMapping = connection.SubjectMapping, Subject = authentication.Subject, ActorId = actor.ActorId };
            db.ExternalIdentities.Add(identity);
            audit.Append(db, AuditSource.SignIn(actor.ActorId, authentication.TenantId, request),
                (link is null ? AuditActions.IdentityCreated : AuditActions.IdentityLinked).For(AuditRef.Actor(actor.ActorId)).WithTime(now));
            if (link is not null)
            {
                actor.SecurityRevision = checked(actor.SecurityRevision + 1);
                ChangeFeed.Record(db, ChangeKind.ActorSecurity, null, actor.ActorId, actor.SecurityRevision);
            }
        }
        identity.DisplayName = authentication.DisplayName;
        identity.Email = authentication.Email;
        identity.VerifiedAt = now;
        await MemberNames.RefreshUserAsync(db, actor.ActorId, cancellationToken);
        var groupValues = authentication.GroupClaimValues is { } carried ? await MappedGroupValuesAsync(authentication.TenantId, connection.ConnectionId, carried,
            cancellationToken) : null;
        // The membership's credential revision, removed or not; a later restriction or lift advances it and leaves this session unusable.
        var credentialRevision = await db.AcrossTenants(db.Memberships).IgnoreQueryFilters([CorfedoQueryFilters.SoftDeletion])
            .Where(x => x.TenantId == authentication.TenantId && x.ActorId == actor.ActorId).Select(x => (long?)x.CredentialRevision)
            .SingleOrDefaultAsync(cancellationToken);
        var session = new AuthenticationSession { SessionId = Guid.NewGuid(), ActorId = actor.ActorId, ConnectionId = connection.ConnectionId,
            IdentityRevision = connection.IdentityRevision, TenantId = authentication.TenantId,
            ActorSecurityRevision = actor.SecurityRevision, CredentialRevision = credentialRevision, CreatedAt = now, ExpiresAt = now.AddHours(8),
            UpstreamAuthenticatedAt = authentication.AuthenticatedAt, UpstreamAcr = authentication.AuthenticationContextClass,
            UpstreamAmr = authentication.AuthenticationMethods.ToArray(),
            AdmissionClaims = authentication.AdmissionClaims.Select(x => new SessionAdmissionClaim { Claim = x.Claim, Count = x.Count, Values = x.Values.ToArray() }).ToList(),
            GroupClaimValues = groupValues };
        db.AuthenticationSessions.Add(session);
        audit.Append(db, AuditSource.SignIn(actor.ActorId, authentication.TenantId, request), AuditActions.SessionCreated.For(AuditRef.Session(session.SessionId))
            .With(AuditReferenceRole.Owner, AuditRef.Actor(actor.ActorId))
            .With(AuditReferenceRole.Connection, AuditRef.SignInConnection(connection.ConnectionId, connection.Name)).WithTime(now));
        ChangeFeed.Record(db, ChangeKind.SessionSecurity, null, session.SessionId, session.Revision);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return SessionAdmission.Snapshot(session);
    }

    // The carried values a live claims group of the connection lists; the session records only those, bounded by the groups' values.
    private async Task<string[]> MappedGroupValuesAsync(Guid tenantId, Guid connectionId, IReadOnlyList<string> carried, CancellationToken cancellationToken)
    {
        var values = carried.ToArray();
        return await (from value in db.AcrossTenants(db.GroupClaimValues)
                      join owner in db.AcrossTenants(db.Groups).IgnoreQueryFilters([CorfedoQueryFilters.SoftDeletion])
                          on new { value.TenantId, value.GroupId } equals new { owner.TenantId, owner.GroupId }
                      where value.TenantId == tenantId && owner.SourceConnectionId == connectionId && !owner.IsDeleted && values.Contains(value.ClaimValue)
                      select value.ClaimValue).Distinct().OrderBy(x => x).ToArrayAsync(cancellationToken);
    }

    private static OperationFailure Denied() => new(FailureCode.Unauthenticated, "Current identity authentication is required.");
}
