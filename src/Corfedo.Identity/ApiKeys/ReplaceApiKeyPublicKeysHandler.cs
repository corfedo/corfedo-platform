using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Identity.ClientConnections;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;
using Corfedo.Data.Entities.OAuth;
using OpenIddict.Abstractions;

namespace Corfedo.Identity.ApiKeys;

public sealed class ReplaceApiKeyPublicKeysHandler(CorfedoDbContext db, IApplicationAccess authorization, OperationAccess operation, ICurrentActor caller,
    IOpenIddictApplicationManager applications, ClientConnectionRevocation revocation, AuditLog audit, AuditSource source, TimeProvider time)
    : IOperationHandler<ReplaceApiKeyPublicKeysRequest, ReplaceApiKeyPublicKeysResponse>
{
    public async ValueTask<ReplaceApiKeyPublicKeysResponse> Handle(ReplaceApiKeyPublicKeysRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireSharedAsync(db, caller.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        var access = operation.Tenant;
        var connection = await revocation.LockAsync(request.ClientConnectionId, cancellationToken);
        if (connection is not { Kind: ClientConnectionKind.ApiKey }) throw new OperationFailure(FailureCode.NotFound, "The API key does not exist.");
        var actorKind = await db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking()
            .Where(x => x.ActorId == connection.ActorId).Select(x => (ActorKind?)x.Kind).SingleOrDefaultAsync(cancellationToken);
        var allowed = actorKind == ActorKind.User && connection.ActorId == caller.ActorId
            || actorKind == ActorKind.ServiceAccount && (access.Permissions & TenantPermissions.ServiceAccountsWrite) != 0
                && await db.ServiceAccounts.AsNoTracking().AnyAsync(x => x.ActorId == connection.ActorId, cancellationToken);
        if (!allowed) throw new OperationFailure(FailureCode.NotFound, "The API key does not exist.");
        var result = await ApiKeyProvisioning.ReplaceKeysAsync(db, applications, revocation, request.ClientConnectionId,
            request.RetainKeyIds, request.AddPublicKeys, request.ExpectedRevision, audit, source, time.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }
}
