using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;

namespace Corfedo.Identity.ApiKeys;

public sealed class CreatePersonalApiKeyHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller,
    IOpenIddictApplicationManager applications, IOpenIddictAuthorizationManager authorizations, ApiKeyLimits installation,
    Corfedo.Runtime.Hosting.HostingOptions hosting, AuditLog audit, AuditSource source, TimeProvider time)
    : IOperationHandler<CreatePersonalApiKeyRequest, CreatePersonalApiKeyResponse>
{
    public async ValueTask<CreatePersonalApiKeyResponse> Handle(CreatePersonalApiKeyRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireSharedAsync(db, caller.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        if (!await db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking()
            .AnyAsync(x => x.ActorId == caller.ActorId && x.Kind == ActorKind.User, cancellationToken))
            throw new OperationFailure(FailureCode.PermissionDenied, "Personal API keys require a user actor.");
        var result = await ApiKeyProvisioning.CreateAsync(db, applications, authorizations, installation, hosting, audit, source,
            caller.TenantId, caller.ActorId, request.Label, request.Capabilities, request.RepositorySelection,
            request.PublicKey, request.ExpiresAt, request.Networks, time.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Key = result };
    }
}
