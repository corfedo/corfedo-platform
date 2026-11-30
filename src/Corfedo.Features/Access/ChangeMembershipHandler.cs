using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Audit;
using Corfedo.Identity.ClientConnections;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Access.SignIn;

namespace Corfedo.Features.Access;

public sealed class ChangeMembershipHandler(CorfedoDbContext db, IApplicationAccess authorization,
    ICurrentActor invocation, TenantAccessRevisionUpdater revisions,
    MemberCredentialRevocation credentials, AuditSource source)
    : IOperationHandler<ChangeMembershipRequest, ChangeMembershipResponse>
{
    public async ValueTask<ChangeMembershipResponse> Handle(ChangeMembershipRequest request, CancellationToken cancellationToken)
    {
        var authority = invocation;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var access = await TenantAccessLock.AcquireAsync(db, authority.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        if (request.Role == AccessMemberRole.Administrator && !await db.Memberships.AnyAsync(
            x => x.ActorId == invocation.ActorId && x.Role == MembershipRole.Administrator && x.State == MembershipState.Active, cancellationToken))
            throw new OperationFailure(FailureCode.PermissionDenied, "Only an administrator can grant administrator membership.");
        if (access is null || access.Revision != request.ExpectedAccessRevision)
            throw new OperationFailure(FailureCode.RevisionChanged, "Tenant access changed. Reload before editing membership.");
        var member = await db.Memberships.SingleOrDefaultAsync(x => x.ActorId == request.ActorId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The tenant member does not exist.");
        var role = request.Role == AccessMemberRole.Administrator ? MembershipRole.Administrator : MembershipRole.Member;
        var state = request.State == AccessMemberState.Active ? MembershipState.Active : MembershipState.Suspended;
        var actor = await db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking()
            .SingleAsync(x => x.ActorId == member.ActorId, cancellationToken);
        if (role == MembershipRole.Administrator && actor.Kind != ActorKind.User)
            throw new OperationFailure(FailureCode.InvalidArgument, "Tenant administrator membership requires a user actor.");
        var demotesAdministrator = member is { Role: MembershipRole.Administrator, State: MembershipState.Active }
            && (role != MembershipRole.Administrator || state != MembershipState.Active);
        if (member.Role != role || member.State != state)
        {
            var detail = new MembershipChangedDetail
            {
                Role = member.Role == role ? null : new() { From = AuditNames.Of(member.Role), To = AuditNames.Of(role) },
                State = member.State == state ? null : new() { From = AuditNames.Of(member.State), To = AuditNames.Of(state) }
            };
            var (suspends, lifts) = (member.State == MembershipState.Active && state == MembershipState.Suspended,
                member.State == MembershipState.Suspended && state == MembershipState.Active);
            member.Role = role;
            member.State = state;
            if (suspends) await credentials.RevokeAsync(member, source, MemberRestriction.Suspended, cancellationToken);
            if (lifts) member.AdvanceCredentialRevision();
            await revisions.AdvanceAsync(access, source, ChangeKind.MemberAccess, member.ActorId,
                AuditActions.MembershipChanged.For(AuditRef.Actor(member.ActorId), detail));
            // Demoting or suspending an active administrator must leave an active administrator who could sign in.
            if (demotesAdministrator)
            {
                await db.SaveChangesAsync(cancellationToken);
                await SignInAdministration.RequireAdministratorSignInAsync(db, authority.TenantId, await SignInAdministration.AllowedTrustsAsync(db, null, cancellationToken), null,
                    cancellationToken);
            }

            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        else await transaction.CommitAsync(cancellationToken);
        return new() { ActorId = member.ActorId, Role = request.Role, State = request.State, AccessRevision = access.Revision };
    }
}
