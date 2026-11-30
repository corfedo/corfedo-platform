using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Access.Scim;
using Corfedo.Identity.Setup;
using Corfedo.Runtime.Audit;

namespace Corfedo.Features.Access.Setup.Recovery;

/// <summary>
/// Recovery's two ways out of a directory that keeps every administrator out: setting it from Required to Syncing, and detaching it. Both run
/// as an administrator's change does, without the administrator safeguard, before an appointment.
/// </summary>
public sealed class RecoveryDirectoryHandlers(CorfedoDbContext db, ICurrentActor caller, ISetupAuthority authority, ScimDirectoryLifecycle lifecycle,
    AuditSource source, TimeProvider time)
    : IOperationHandler<SyncRecoveryDirectoryRequest, SyncRecoveryDirectoryResponse>,
        IOperationHandler<DetachRecoveryDirectoryRequest, DetachRecoveryDirectoryResponse>
{
    public async ValueTask<SyncRecoveryDirectoryResponse> Handle(SyncRecoveryDirectoryRequest request, CancellationToken cancellationToken)
    {
        await using var scope = await SetupScope.BeginAsync(db, caller, authority, SetupPurpose.Recovery, exclusive: true, cancellationToken);
        var access = scope.RequireWorkspace();
        var (directory, name) = await ScimDetachmentHandlers.LiveAsync(db, request.DirectoryId, request.ExpectedRevision, cancellationToken);
        if (directory.State != ScimDirectoryState.Required)
            throw new OperationFailure(FailureCode.Conflict, "The directory does not require provisioning.");
        await lifecycle.SetStateAsync(access, directory, name, ScimDirectoryState.Syncing, source, time.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await scope.Transaction.CommitAsync(cancellationToken);
        return new() { DirectoryId = directory.DirectoryId, Revision = directory.Revision };
    }

    public async ValueTask<DetachRecoveryDirectoryResponse> Handle(DetachRecoveryDirectoryRequest request, CancellationToken cancellationToken)
    {
        await using var scope = await SetupScope.BeginAsync(db, caller, authority, SetupPurpose.Recovery, exclusive: true, cancellationToken);
        var access = scope.RequireWorkspace();
        var (directory, name) = await ScimDetachmentHandlers.LiveAsync(db, request.DirectoryId, request.ExpectedRevision, cancellationToken);
        await lifecycle.DetachAsync(access, directory, name, source, time.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await scope.Transaction.CommitAsync(cancellationToken);
        return new() { DirectoryId = directory.DirectoryId, Revision = directory.Revision };
    }
}
