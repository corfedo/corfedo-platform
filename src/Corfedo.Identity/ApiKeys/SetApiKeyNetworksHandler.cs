using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Identity.ClientConnections;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.ApiKeys;

public sealed class SetApiKeyNetworksHandler(CorfedoDbContext db, IApplicationAccess authorization, OperationAccess operation, ICurrentActor caller,
    ClientConnectionRevocation revocation, AuditLog audit, AuditSource source, TimeProvider time)
    : IOperationHandler<SetApiKeyNetworksRequest, SetApiKeyNetworksResponse>
{
    public async ValueTask<SetApiKeyNetworksResponse> Handle(SetApiKeyNetworksRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireSharedAsync(db, caller.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        var connection = await revocation.LockAsync(request.ClientConnectionId, cancellationToken);
        if (connection is not { Kind: ClientConnectionKind.ApiKey }) throw new OperationFailure(FailureCode.NotFound, "The API key does not exist.");
        var actorKind = await db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking()
            .Where(x => x.ActorId == connection.ActorId).Select(x => (ActorKind?)x.Kind).SingleOrDefaultAsync(cancellationToken);
        var allowed = actorKind == ActorKind.User && connection.ActorId == caller.ActorId
            || actorKind == ActorKind.ServiceAccount && (operation.Tenant.Permissions & TenantPermissions.ServiceAccountsWrite) != 0
                && await db.ServiceAccounts.AsNoTracking().AnyAsync(x => x.ActorId == connection.ActorId, cancellationToken);
        if (!allowed) throw new OperationFailure(FailureCode.NotFound, "The API key does not exist.");
        var result = await ApiKeyProvisioning.SetNetworksAsync(db, revocation, request.ClientConnectionId, request.Networks, request.ExpectedRevision,
            audit, source, time.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }
}
