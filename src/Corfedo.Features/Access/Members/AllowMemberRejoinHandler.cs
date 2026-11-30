using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Members;

/// <summary>
/// Clears the local suspension of a removed member, which admission otherwise keeps out. The membership stays removed; the person's next
/// sign-in is admitted when the connection's conditions hold.
/// </summary>
public sealed class AllowMemberRejoinHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller, TenantAccessRevisionUpdater revisions,
    AuditSource source)
    : IOperationHandler<AllowMemberRejoinRequest, AllowMemberRejoinResponse>
{
    public async ValueTask<AllowMemberRejoinResponse> Handle(AllowMemberRejoinRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var access = await TenantAccessLock.AcquireAsync(db, caller.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        if (access is null || access.Revision != request.ExpectedAccessRevision)
            throw new OperationFailure(FailureCode.RevisionChanged, "Tenant access changed. Reload before allowing a member to rejoin.");
        var member = await db.Memberships.IgnoreQueryFilters([CorfedoQueryFilters.SoftDeletion])
            .SingleOrDefaultAsync(x => x.ActorId == request.ActorId && x.RemovedAt != null && x.State == MembershipState.Suspended, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "No removed member is kept out by a suspension.");
        member.State = MembershipState.Active;
        member.AdvanceCredentialRevision();
        await revisions.AdvanceAsync(access, source, ChangeKind.MemberAccess, member.ActorId, AuditActions.MembershipChanged.For(AuditRef.Actor(member.ActorId),
            new() { State = new() { From = AuditNames.Of(MembershipState.Suspended), To = AuditNames.Of(MembershipState.Active) } }));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { ActorId = member.ActorId, AccessRevision = access.Revision };
    }
}
