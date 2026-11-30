using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;

namespace Corfedo.Identity.ApiKeys;

public sealed class CreateServiceAccountApiKeyHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller,
    IOpenIddictApplicationManager applications, IOpenIddictAuthorizationManager authorizations, ApiKeyLimits installation,
    Corfedo.Runtime.Hosting.HostingOptions hosting, AuditLog audit, AuditSource source, TimeProvider time)
    : IOperationHandler<CreateServiceAccountApiKeyRequest, CreateServiceAccountApiKeyResponse>
{
    public async ValueTask<CreateServiceAccountApiKeyResponse> Handle(CreateServiceAccountApiKeyRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireSharedAsync(db, caller.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        if (!await db.ServiceAccounts.AsNoTracking().AnyAsync(x => x.ActorId == request.ActorId, cancellationToken))
            throw new OperationFailure(FailureCode.NotFound, "The service account does not exist.");
        // The caller limits the key to repositories they can see; the account's own access is checked when the key is created.
        if (request.RepositorySelection.Mode == ResourceSelectionMode.Only)
        {
            var ids = request.RepositorySelection.Ids.ToArray();
            if (await authorization.Repositories(RepositoryPermissions.MetadataRead).CountAsync(x => ids.Contains(x.RepositoryId), cancellationToken) != ids.Length)
                throw new OperationFailure(FailureCode.PermissionDenied, "The repository selection is not available for these permissions.");
        }
        var result = await ApiKeyProvisioning.CreateAsync(db, applications, authorizations, installation, hosting, audit, source,
            caller.TenantId, request.ActorId, request.Label, request.Capabilities, request.RepositorySelection,
            request.PublicKey, request.ExpiresAt, request.Networks, time.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Key = result };
    }
}
