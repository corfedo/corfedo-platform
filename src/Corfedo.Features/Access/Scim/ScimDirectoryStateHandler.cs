using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Access.Scim.Users;
using Corfedo.Features.Access.SignIn;
using Corfedo.Runtime.Audit;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Scim;

/// <summary>
/// A directory's state and the members its Required state keeps out. Draft → Syncing needs a test sign-in that proved the identity mapping at
/// the connection's current identity revision, and requests the job that applies the staged users in the same transaction. Syncing →
/// Required confirms the covered members without a directory user at the access revision the administrator saw: their credentials are revoked
/// and their access revisions advance, and an administrator must still be able to sign in afterwards. Required → Syncing advances the
/// credential revision of the same members, so they return with a fresh sign-in.
/// </summary>
public sealed class ScimDirectoryStateHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller, AuditSource source,
    JobOperations jobs, ScimDirectoryLifecycle lifecycle, TimeProvider time)
    : IOperationHandler<SetScimDirectoryStateRequest, SetScimDirectoryStateResponse>, IOperationHandler<GetScimCoverageRequest, GetScimCoverageResponse>
{
    public async ValueTask<GetScimCoverageResponse> Handle(GetScimCoverageRequest request, CancellationToken cancellationToken)
    {
        await authorization.RequireDeclaredAsync(cancellationToken);
        var directory = await db.ScimDirectories.AsNoTracking()
            .SingleOrDefaultAsync(x => x.DirectoryId == request.DirectoryId && x.State != ScimDirectoryState.Detached, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The provisioning directory does not exist.");
        // Read first: a later change advances it, so a confirmation of this list fails rather than confirming a list it did not show.
        var access = await db.TenantAccessStates.AsNoTracking().Where(x => x.TenantId == caller.TenantId).Select(x => x.Revision).SingleAsync(cancellationToken);
        var members = await ScimCoverage.Unprovisioned(db, directory).AsNoTracking().OrderBy(x => x.DisplayName).ThenBy(x => x.ActorId)
            .Select(x => new ScimListedMember { ActorId = x.ActorId, DisplayName = x.DisplayName, Administrator = x.Role == MembershipRole.Administrator })
            .ToListAsync(cancellationToken);
        return new() { DirectoryId = directory.DirectoryId, AccessRevision = access, Members = members };
    }

    public async ValueTask<SetScimDirectoryStateResponse> Handle(SetScimDirectoryStateRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await SignInAdministration.BeginAsync(db, authorization, caller, cancellationToken);
        var access = await db.TenantAccessStates.SingleAsync(x => x.TenantId == caller.TenantId, cancellationToken);
        var found = await (from directory in db.ScimDirectories
                           join connection in db.SignInConnections on directory.ConnectionId equals connection.ConnectionId
                           where directory.DirectoryId == request.DirectoryId && directory.State != ScimDirectoryState.Detached
                           select new { directory, connection.Name, connection.IdentityRevision }).SingleOrDefaultAsync(cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The provisioning directory does not exist.");
        var target = found.directory;
        if (target.Revision != request.ExpectedRevision)
            throw new OperationFailure(FailureCode.RevisionChanged, "The directory changed. Reload before changing its state.");
        var state = (ScimDirectoryState)request.State;
        var from = target.State;
        if (from == state)
        {
            await transaction.CommitAsync(cancellationToken);
            return Response(target, access);
        }

        switch (from, state)
        {
            case (ScimDirectoryState.Draft, ScimDirectoryState.Syncing):
                if (target.ProvenIdentityRevision != found.IdentityRevision)
                    throw new OperationFailure(FailureCode.Conflict, "Prove the directory with a test sign-in of a provisioned person first.");
                break;
            case (ScimDirectoryState.Syncing, ScimDirectoryState.Required):
                if (request.ExpectedAccessRevision != access.Revision)
                    throw new OperationFailure(FailureCode.RevisionChanged, "Workspace access changed. Review the members provisioning keeps out again.");
                break;
            case (ScimDirectoryState.Required, ScimDirectoryState.Syncing):
                break;
            default:
                throw new OperationFailure(FailureCode.Conflict, "A draft directory starts syncing before it can require provisioning.");
        }

        // The members Required keeps out are evaluated under the tenant access lock before the state changes.
        await lifecycle.SetStateAsync(access, target, found.Name, state, source, time.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        // Effective access already evaluates the saved Required state, so this asks whether an administrator keeps a way in.
        if (state == ScimDirectoryState.Required)
            await SignInAdministration.RequireAdministratorSignInAsync(db, caller.TenantId, await SignInAdministration.AllowedTrustsAsync(db, null, cancellationToken), null,
                cancellationToken);
        if (from == ScimDirectoryState.Draft) await ScimUserApplication.RequestAsync(db, jobs, target, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Response(target, access);
    }

    private static SetScimDirectoryStateResponse Response(ScimDirectory directory, TenantAccessState access) => new()
    {
        DirectoryId = directory.DirectoryId, Revision = directory.Revision, State = (AccessScimState)directory.State, AccessRevision = access.Revision
    };
}
