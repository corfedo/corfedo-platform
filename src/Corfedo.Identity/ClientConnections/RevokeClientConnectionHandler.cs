using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Identity.ApiKeys;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;

namespace Corfedo.Identity.ClientConnections;

/// <summary>
/// Revokes one connection in a single operation transaction: the authorization check, the framework authorization and token
/// status changes, the connection revision, audit and change feed commit together or not at all.
/// </summary>
public sealed class RevokeClientConnectionHandler(CorfedoDbContext db, IApplicationAccess authorization, OperationAccess operation,
    ICurrentActor invocation, ClientConnectionRevocation revocation, IOpenIddictApplicationManager applications, AuditSource source)
    : IOperationHandler<RevokeClientConnectionRequest, RevokeClientConnectionResponse>
{
    public async ValueTask<RevokeClientConnectionResponse> Handle(RevokeClientConnectionRequest request, CancellationToken cancellationToken)
    {
        var authority = invocation;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // The shared lock keeps the caller's membership and grants stable until the revocation commits.
        await TenantAccessLock.AcquireSharedAsync(db, authority.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        var access = operation.Tenant;
        var connection = await revocation.LockAsync(request.ClientConnectionId, cancellationToken);
        // Another member's connection is indistinguishable from a missing one unless the caller manages access.
        var managesServiceAccount = connection?.Kind == ClientConnectionKind.ApiKey
            && (access.Permissions & TenantPermissions.ServiceAccountsWrite) != 0
            && await db.Actors.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).AsNoTracking()
                .AnyAsync(x => x.ActorId == connection.ActorId && x.Kind == ActorKind.ServiceAccount, cancellationToken);
        if (connection is null || (connection.ActorId != authority.ActorId && (access.Permissions & TenantPermissions.ClientApplicationsWrite) == 0 && !managesServiceAccount))
            throw new OperationFailure(FailureCode.NotFound, "The connection does not exist.");
        var revoked = connection.Kind == ClientConnectionKind.ApiKey
            ? await ApiKeyProvisioning.RevokeLockedAsync(db, applications, revocation, connection, source, ConnectionRevocationCause.Requested, cancellationToken)
            : await revocation.RevokeLockedAsync(connection, source, ConnectionRevocationCause.Requested, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { ClientConnectionId = connection.ClientConnectionId, Revoked = revoked, Revision = connection.Revision };
    }
}
