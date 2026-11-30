using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Authorization;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.ServiceAccounts;

public sealed class CreateServiceAccountHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor caller, AuditLog audit,
    AuditSource source, TimeProvider time)
    : IOperationHandler<CreateServiceAccountRequest, CreateServiceAccountResponse>
{
    public async ValueTask<CreateServiceAccountResponse> Handle(CreateServiceAccountRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var access = await TenantAccessLock.AcquireAsync(db, caller.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        if (access is null) throw new OperationFailure(FailureCode.PermissionDenied, "Current tenant access is required.");
        var roles = request.TenantRoles.Select(x => (TenantRole)x).ToArray();
        foreach (var role in roles)
        {
            var permissions = RoleExpansion.Of(role);
            await authorization.RequireTenantRolePermissionsAsync(permissions with { Tenant = TenantPermissions.MembersWrite | permissions.Tenant }, cancellationToken);
        }
        foreach (var id in request.RepositoryReaderIds.Order())
            await authorization.RequireRepositoryAsync(id, RepositoryPermissions.AdministrationWrite | RoleExpansion.Of(RepositoryRole.Reader), cancellationToken);
        var profile = await ServiceAccountMutation.CreateAsync(db, access, audit, source, request.Name, request.Description,
            roles, request.RepositoryReaderIds, time.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        var result = await ServiceAccountViews.Query(db).SingleAsync(x => x.ActorId == profile.ActorId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { ServiceAccount = result };
    }
}
