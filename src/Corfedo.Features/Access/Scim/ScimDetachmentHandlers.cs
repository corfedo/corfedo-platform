using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Access.SignIn;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Access.Scim;

/// <summary>
/// An administrator's detachment of a directory: the lists its confirmation shows, and the detachment at the access revision they were read
/// at, under the administrator safeguard.
/// </summary>
public sealed class ScimDetachmentHandlers(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller, AuditSource source,
    ScimDirectoryLifecycle lifecycle, TimeProvider time)
    : IOperationHandler<GetScimDetachmentRequest, GetScimDetachmentResponse>, IOperationHandler<DetachScimDirectoryRequest, DetachScimDirectoryResponse>
{
    public async ValueTask<GetScimDetachmentResponse> Handle(GetScimDetachmentRequest request, CancellationToken cancellationToken)
    {
        await authorization.RequireDeclaredAsync(cancellationToken);
        var directory = await db.ScimDirectories.AsNoTracking()
            .SingleOrDefaultAsync(x => x.DirectoryId == request.DirectoryId && x.State != ScimDirectoryState.Detached, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The provisioning directory does not exist.");
        // Read first: a later change advances it, so a confirmation of these lists fails rather than confirming lists it did not show.
        var access = await db.TenantAccessStates.AsNoTracking().Where(x => x.TenantId == caller.TenantId).Select(x => x.Revision).SingleAsync(cancellationToken);
        return await ScimDirectoryLifecycle.PreviewAsync(db, directory, access, cancellationToken);
    }

    public async ValueTask<DetachScimDirectoryResponse> Handle(DetachScimDirectoryRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await SignInAdministration.BeginAsync(db, authorization, caller, cancellationToken);
        var access = await db.TenantAccessStates.SingleAsync(x => x.TenantId == caller.TenantId, cancellationToken);
        var (directory, name) = await LiveAsync(db, request.DirectoryId, request.ExpectedRevision, cancellationToken);
        if (request.ExpectedAccessRevision != access.Revision)
            throw new OperationFailure(FailureCode.RevisionChanged, "Workspace access changed. Review what detaching changes again.");
        await lifecycle.DetachAsync(access, directory, name, source, time.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await SignInAdministration.RequireAdministratorSignInAsync(db, caller.TenantId, await SignInAdministration.AllowedTrustsAsync(db, null, cancellationToken), null,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { DirectoryId = directory.DirectoryId, Revision = directory.Revision, AccessRevision = access.Revision };
    }

    /// <summary>The live directory at the expected revision, with the name of its connection, which labels it.</summary>
    internal static async Task<(ScimDirectory Directory, string Name)> LiveAsync(CorfedoDbContext db, Guid directoryId, long expectedRevision,
        CancellationToken cancellationToken)
    {
        var found = await (from directory in db.ScimDirectories
                           join connection in db.SignInConnections on directory.ConnectionId equals connection.ConnectionId
                           where directory.DirectoryId == directoryId && directory.State != ScimDirectoryState.Detached
                           select new { directory, connection.Name }).SingleOrDefaultAsync(cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The provisioning directory does not exist.");
        if (found.directory.Revision != expectedRevision)
            throw new OperationFailure(FailureCode.RevisionChanged, "The directory changed. Reload before changing it.");
        return (found.directory, found.Name);
    }
}
