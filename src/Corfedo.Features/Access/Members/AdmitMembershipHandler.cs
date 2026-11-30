using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Identity.Admission;
using Corfedo.Identity.SignIn;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Authorization;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Members;

/// <summary>
/// Admits the signed-in caller to the workspace. An active membership is confirmed and a suspended one stays suspended, also when it was
/// removed; an active membership whose directories withhold access (deactivated by its managing directory, or not provisioned in a
/// directory that requires provisioning) is not confirmed and returns why. A removed membership whose latest directory user was deleted is
/// not restored while that directory is attached (the readmission barrier): only the directory provisions the person again. Without a
/// membership, or with a removed active one, the caller becomes an active Member when the session's connection is still enabled and allowed
/// at the session's identity revision and the claims the session recorded satisfy that connection's working admission conditions. A removed
/// membership is restored on its row, which the caller's history references. Confirming or admitting a member records the sign-in's time
/// and connection on the membership, and reconciles the connection's claims groups: the member belongs to exactly those live claims groups
/// of the connection whose values the sign-in carried. Admitting a member also records the membership's credential revision on a session
/// authenticated without a membership; a confirmed member's session already carries the current revision, because admission evidence is
/// only returned for a current session. Suspended, withheld and not admitted callers are not reconciled.
/// </summary>
public sealed class AdmitMembershipHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller, ISessionAdmissionEvidence evidence,
    TenantAccessRevisionUpdater revisions, AuditSource source, TimeProvider time) : IOperationHandler<AdmitMembershipRequest, AdmitMembershipResponse>
{
    public async ValueTask<AdmitMembershipResponse> Handle(AdmitMembershipRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var access = await TenantAccessLock.AcquireAsync(db, caller.TenantId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The workspace is not available.");
        await authorization.RequireUserIdentityAsync(cancellationToken);
        var session = await evidence.GetAsync(cancellationToken)
            ?? throw new OperationFailure(FailureCode.PermissionDenied, "Workspace admission requires the caller's browser session.");
        var member = await db.Memberships.IgnoreQueryFilters([CorfedoQueryFilters.SoftDeletion])
            .SingleOrDefaultAsync(x => x.ActorId == caller.ActorId, cancellationToken);
        if (member is { RemovedAt: null })
        {
            var standing = member.State == MembershipState.Active
                ? await ProductAccessQueries.DirectoryStandingAsync(db, caller.TenantId, caller.ActorId, cancellationToken) : null;
            if (standing is DirectoryStanding.Deactivated or DirectoryStanding.NotProvisioned)
            {
                await transaction.CommitAsync(cancellationToken);
                return Response(standing == DirectoryStanding.Deactivated ? AccessAdmission.DirectoryDeactivated : AccessAdmission.NotProvisioned, access);
            }

            if (member.State == MembershipState.Active)
            {
                RecordSignIn(member, session);
                var groups = await ReconcileGroupsAsync(session, cancellationToken);
                if (groups.Entries.Count > 0)
                {
                    await revisions.AdvanceAsync(access, source, ChangeKind.MemberAccess, caller.ActorId, groups.Entries);
                    groups.Announce(db, access);
                }

                await db.SaveChangesAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return Response(member.State == MembershipState.Active ? AccessAdmission.Member : AccessAdmission.Suspended, access);
        }

        // A removed member who was suspended stays out until an administrator allows rejoining.
        if (member is { State: MembershipState.Suspended })
        {
            await transaction.CommitAsync(cancellationToken);
            return Response(AccessAdmission.Suspended, access);
        }

        if (member is not null && await ProductAccessQueries.RemovedByDirectoryAsync(db, caller.TenantId, caller.ActorId, cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return Response(AccessAdmission.RemovedByDirectory, access);
        }

        // While a directory requires provisioning, it alone brings in the people it covers.
        if (await ProductAccessQueries.NotProvisionedAsync(db, caller.TenantId, caller.ActorId, cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return Response(AccessAdmission.NotProvisioned, access);
        }

        var working = await (from connection in db.SignInConnections
                             join allowed in db.TenantSignInConnections on connection.ConnectionId equals allowed.ConnectionId
                             join revision in db.SignInConnectionRevisions
                                 on new { connection.ConnectionId, Revision = connection.WorkingRevision!.Value } equals new { revision.ConnectionId, revision.Revision }
                             where connection.ConnectionId == session.ConnectionId && connection.State == SignInConnectionState.Enabled
                                 && connection.IdentityRevision == session.IdentityRevision
                             select new { revision.AdmissionConditions, connection.Name }).AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (working is null || !AdmissionEvaluation.Admits(working.AdmissionConditions, session.Claims))
        {
            await transaction.CommitAsync(cancellationToken);
            return Response(AccessAdmission.NotAdmitted, access);
        }

        var admission = member is null ? MembershipAdmission.Created : MembershipAdmission.Restored;
        if (member is null)
        {
            member = new() { TenantId = caller.TenantId, ActorId = caller.ActorId };
            db.Memberships.Add(member);
        }

        member.Role = MembershipRole.Member;
        member.State = MembershipState.Active;
        member.PersonalApiKeys = MemberApiKeyPolicy.Inherit;
        member.RemovedAt = null;
        member.DisplayName = await MemberNames.UserAsync(db, caller.ActorId, cancellationToken);
        RecordSignIn(member, session);
        await evidence.RecordCredentialRevisionAsync(session, member, cancellationToken);
        var joined = await ReconcileGroupsAsync(session, cancellationToken);
        await revisions.AdvanceAsync(access, source, ChangeKind.MemberAccess, caller.ActorId, [AuditActions.MembershipAdmitted
            .For(AuditRef.Actor(caller.ActorId), new() { Admission = admission })
            .With(AuditReferenceRole.Connection, AuditRef.SignInConnection(session.ConnectionId, working.Name)), .. joined.Entries]);
        joined.Announce(db, access);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Response(AccessAdmission.Admitted, access);
    }

    /// <summary>
    /// Adds the caller to the connection's claims groups whose values the session carried and removes them from its other claims groups; each
    /// changed group's revision advances. The result's audit entries belong to the caller's access change, after which it announces the groups.
    /// </summary>
    private async Task<GroupReconciliation> ReconcileGroupsAsync(SessionAdmissionEvidence session, CancellationToken cancellationToken)
    {
        if (session.GroupClaimValues is not { } carried) return GroupReconciliation.None;
        var groups = await db.Groups.Where(x => x.SourceKind == GroupSourceKind.SignInClaims && x.SourceConnectionId == session.ConnectionId)
            .ToDictionaryAsync(x => x.GroupId, cancellationToken);
        if (groups.Count == 0) return GroupReconciliation.None;
        var ids = groups.Keys.ToArray();
        var values = carried.ToArray();
        var desired = (await db.GroupClaimValues.Where(x => ids.Contains(x.GroupId) && values.Contains(x.ClaimValue)).Select(x => x.GroupId).Distinct()
            .ToListAsync(cancellationToken)).ToHashSet();
        var current = await db.GroupMembers.Where(x => x.ActorId == caller.ActorId && ids.Contains(x.GroupId)).ToListAsync(cancellationToken);
        var added = desired.Where(x => current.All(member => member.GroupId != x)).Order().ToArray();
        var removed = current.Where(x => !desired.Contains(x.GroupId)).OrderBy(x => x.GroupId).ToArray();
        if (added.Length + removed.Length == 0) return GroupReconciliation.None;
        var name = await db.SignInConnections.Where(x => x.ConnectionId == session.ConnectionId).Select(x => x.Name).SingleAsync(cancellationToken);
        db.GroupMembers.AddRange(added.Select(group => new GroupMember { TenantId = caller.TenantId, GroupId = group, ActorId = caller.ActorId }));
        db.GroupMembers.RemoveRange(removed);
        var entries = new List<AuditEntry>();
        foreach (var (group, action) in added.Select(x => (x, AuditActions.GroupMemberAdded)).Concat(removed.Select(x => (x.GroupId, AuditActions.GroupMemberRemoved))))
        {
            var changed = groups[group];
            changed.Revision = checked(changed.Revision + 1);
            entries.Add(action.For(AuditRef.Group(group, changed.Name)).With(AuditReferenceRole.Member, AuditRef.Actor(caller.ActorId))
                .With(AuditReferenceRole.Connection, AuditRef.SignInConnection(session.ConnectionId, name)));
        }
        return new() { Entries = entries, Groups = [.. added, .. removed.Select(x => x.GroupId)] };
    }

    private sealed record GroupReconciliation
    {
        public static readonly GroupReconciliation None = new() { Entries = [], Groups = [] };
        public required IReadOnlyList<AuditEntry> Entries { get; init; }
        public required IReadOnlyList<Guid> Groups { get; init; }

        public void Announce(CorfedoDbContext db, TenantAccessState access)
        {
            foreach (var group in Groups) ChangeFeed.Record(db, ChangeKind.GroupAccess, access.TenantId, group, access.Revision);
        }
    }

    private void RecordSignIn(TenantMembership member, SessionAdmissionEvidence session)
    {
        member.LastSignInAt = time.GetUtcNow();
        member.LastSignInConnectionId = session.ConnectionId;
    }

    private static AdmitMembershipResponse Response(AccessAdmission admission, TenantAccessState access) =>
        new() { Admission = admission, AccessRevision = access.Revision };
}
