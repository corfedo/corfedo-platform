using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Access.SignIn;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Members;

/// <summary>
/// An administrator removes a member from the workspace through <see cref="MemberRemoval"/>. A removed person who signs in again is admitted
/// as a new member when the connection's conditions hold. Refused for service accounts, for members a directory manages (the directory
/// deletes them), and when afterwards no active administrator could sign in.
/// </summary>
public sealed class RemoveMemberHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller, MemberRemoval removal,
    AuditSource source) : IOperationHandler<RemoveMemberRequest, RemoveMemberResponse>
{
    public async ValueTask<RemoveMemberResponse> Handle(RemoveMemberRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var access = await TenantAccessLock.AcquireAsync(db, caller.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        if (access is null || access.Revision != request.ExpectedAccessRevision)
            throw new OperationFailure(FailureCode.RevisionChanged, "Tenant access changed. Reload before removing a member.");
        var member = await db.Memberships.SingleOrDefaultAsync(x => x.ActorId == request.ActorId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The tenant member does not exist.");
        if (await db.ServiceAccounts.AnyAsync(x => x.ActorId == member.ActorId, cancellationToken))
            throw new OperationFailure(FailureCode.InvalidArgument, "Service accounts are disabled on their own page. They cannot be removed as members.");
        if (member.SourceDirectoryId is not null)
            throw new OperationFailure(FailureCode.Conflict, "A directory manages this member. Remove them in the directory, or suspend them in Corfedo.");
        await removal.RemoveAsync(access, member, source, null, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        if (member is { Role: MembershipRole.Administrator, State: MembershipState.Active })
            await SignInAdministration.RequireAdministratorSignInAsync(db, caller.TenantId, await SignInAdministration.AllowedTrustsAsync(db, null, cancellationToken), null,
                cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { ActorId = member.ActorId, AccessRevision = access.Revision };
    }
}
