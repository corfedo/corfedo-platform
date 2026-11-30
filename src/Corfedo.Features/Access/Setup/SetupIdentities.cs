using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Identity.SignIn;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Changes;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Setup;

/// <summary>Who setup and recovery make an administrator: the identity of the session's test sign-in, and that identity's membership.</summary>
internal static class SetupIdentities
{
    /// <summary>
    /// The active user actor of the identity, under the subject lock that orders identity creation with sign-in; creates the actor and identity
    /// when the identity does not exist. A disabled account is refused.
    /// </summary>
    public static async Task<Guid> ResolveAsync(CorfedoDbContext db, AuditLog audit, AuditSource source, SignInConnectionRevision revision, SetupSession session,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var subject = session.TestSubject!;
        await IdentityLocks.LockSubjectAsync(db, revision.Issuer, revision.SubjectMapping, subject, cancellationToken);
        var identity = await db.ExternalIdentities.SingleOrDefaultAsync(x => x.Issuer == revision.Issuer && x.SubjectMapping == revision.SubjectMapping
            && x.Subject == subject, cancellationToken);
        if (identity is not null)
        {
            var actor = await db.Actors.FromSqlInterpolated($"SELECT * FROM identity.actors WHERE \"ActorId\" = {identity.ActorId} FOR UPDATE")
                .SingleAsync(cancellationToken);
            if (actor.Kind != ActorKind.User || actor.State != ActorState.Active)
                throw new OperationFailure(FailureCode.Conflict, "A disabled account cannot become an administrator.");
            return actor.ActorId;
        }
        var created = new Actor { ActorId = Guid.NewGuid(), Kind = ActorKind.User };
        db.Actors.Add(created);
        // The session's test sign-in proved the identity.
        db.ExternalIdentities.Add(new() { Issuer = revision.Issuer, SubjectMapping = revision.SubjectMapping, Subject = subject, ActorId = created.ActorId,
            DisplayName = session.TestDisplayName, Email = session.TestEmail, VerifiedAt = session.TestedAt });
        audit.Append(db, source, AuditActions.IdentityCreated.For(AuditRef.Actor(created.ActorId)).WithTime(now));
        return created.ActorId;
    }

    /// <summary>Whether the identity of the session's test belongs to a disabled account.</summary>
    public static Task<bool> DisabledAsync(CorfedoDbContext db, SignInConnectionRevision revision, string subject, CancellationToken cancellationToken) =>
        (from identity in db.ExternalIdentities.AsNoTracking()
         join actor in db.Actors.AsNoTracking() on identity.ActorId equals actor.ActorId
         where identity.Issuer == revision.Issuer && identity.SubjectMapping == revision.SubjectMapping && identity.Subject == subject
             && (actor.Kind != ActorKind.User || actor.State != ActorState.Active)
         select actor).AnyAsync(cancellationToken);

    /// <summary>
    /// Makes the actor an active administrator of the workspace: creates the membership, restores a removed one on its row (which the actor's
    /// history references) or reactivates an existing one, advancing its credential revision. Advances the access revision with a member change.
    /// </summary>
    public static async Task<Contracts.Access.AccessAppointment> AppointAsync(CorfedoDbContext db, TenantAccessState access, Guid actorId,
        CancellationToken cancellationToken)
    {
        var member = await db.Memberships.IgnoreQueryFilters([CorfedoQueryFilters.SoftDeletion]).SingleOrDefaultAsync(x => x.ActorId == actorId, cancellationToken);
        var appointment = member is null ? Contracts.Access.AccessAppointment.Created
            : member.RemovedAt is not null ? Contracts.Access.AccessAppointment.Restored : Contracts.Access.AccessAppointment.Reactivated;
        if (member is null)
        {
            member = new() { TenantId = access.TenantId, ActorId = actorId };
            db.Memberships.Add(member);
        }
        if (appointment != Contracts.Access.AccessAppointment.Reactivated) member.PersonalApiKeys = MemberApiKeyPolicy.Inherit;
        // Appointment lifts whatever kept an existing member out, so the appointee signs in again.
        if (appointment != Contracts.Access.AccessAppointment.Created) member.AdvanceCredentialRevision();
        member.Role = MembershipRole.Administrator;
        member.State = MembershipState.Active;
        member.RemovedAt = null;
        member.DisplayName = await MemberNames.UserAsync(db, actorId, cancellationToken);
        access.Revision = checked(access.Revision + 1);
        ChangeFeed.Record(db, ChangeKind.MemberAccess, access.TenantId, actorId, access.Revision);
        return appointment;
    }
}
