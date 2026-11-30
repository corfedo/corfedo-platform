using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Execution;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Runtime.Authorization;

public sealed class CurrentAuthorization(CorfedoDbContext db, InvocationContext invocation, OperationAccess operation) : IApplicationAccess
{
    public bool Delegates(RepositoryPermissions permissions) => (invocation.Authority.Permissions.Repository & permissions) == permissions;

    public bool DelegatesAllRepositories(RepositoryPermissions permissions) =>
        Delegates(permissions) && invocation.Authority.Selection.Repositories.Mode == ResourceSelectionMode.All;

    public IQueryable<RepositoryAccessSnapshot> Repositories(RepositoryPermissions required)
    {
        var caller = invocation.Authority;
        var delegated = caller.Permissions.Repository;
        var selection = caller.Selection.Repositories;
        var all = selection.Mode == ResourceSelectionMode.All;
        var ids = selection.Ids.ToArray();
        operation.RecordRepositories(required);
        return ProductAccessQueries.Repositories(db, caller.TenantId, caller.ActorId)
            .Where(x => ((long)x.Permissions & (long)delegated & (long)required) == (long)required && (all || ids.Contains(x.RepositoryId)))
            .Select(x => new RepositoryAccessSnapshot
            {
                TenantId = x.TenantId,
                ActorId = x.ActorId,
                RepositoryId = x.RepositoryId,
                Name = x.Name,
                RepositoryRevision = x.RepositoryRevision,
                TenantAccessRevision = x.TenantAccessRevision,
                ActorSecurityRevision = x.ActorSecurityRevision,
                Permissions = (RepositoryPermissions)((long)x.Permissions & (long)delegated)
            });
    }

    public async Task<bool> CoversAllRepositoriesAsync(RepositoryPermissions required, CancellationToken ct)
    {
        operation.RecordRepositories(required);
        if (!DelegatesAllRepositories(required)) return false;
        var caller = invocation.Authority;
        return await ProductAccessQueries.CoversAllRepositories(db, caller.TenantId, caller.ActorId, required).SingleOrDefaultAsync(ct);
    }

    public async Task<RepositoryAccessSnapshot> RequireRepositoryAsync(long repositoryId, RepositoryPermissions required, CancellationToken ct)
    {
        if (repositoryId <= 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "A positive repository ID is required.");
        var snapshot = await Repositories(required).SingleOrDefaultAsync(x => x.RepositoryId == repositoryId, ct) ?? throw Denied();
        operation.RecordRepository(repositoryId, required, snapshot);
        return snapshot;
    }

    public async Task<TenantAccessSnapshot> RequireTenantAsync(TenantPermissions required, CancellationToken ct)
    {
        var caller = invocation.Authority;
        var delegated = caller.Permissions.Tenant;
        var snapshot = await ProductAccessQueries.TenantMember(db, caller.TenantId, caller.ActorId, delegated, required, ct) ?? throw Denied();
        operation.RecordTenant(required, snapshot);
        return snapshot;
    }

    /// <summary>Tenant roles confer global resource access, so a restricted repository selection cannot assign them.</summary>
    public async Task RequireTenantRolePermissionsAsync(DelegatedPermissions permissions, CancellationToken ct)
    {
        var caller = invocation.Authority;
        var (tenant, repository) = (permissions.Tenant, permissions.Repository);
        if (repository != RepositoryPermissions.None && caller.Selection.Repositories.Mode != ResourceSelectionMode.All)
            throw Denied();
        if (!await ProductAccessQueries.Members(db, caller.TenantId, caller.ActorId)
            .AnyAsync(x => ((long)x.TenantPermissions & (long)caller.Permissions.Tenant & (long)tenant) == (long)tenant
                && ((long)x.RepositoryPermissions & (long)caller.Permissions.Repository & (long)repository) == (long)repository, ct))
            throw Denied();
    }

    public async Task RequireUserIdentityAsync(CancellationToken ct)
    {
        var caller = invocation.Authority;
        if (!await ProductAccessQueries.Actors(db, caller.TenantId, caller.ActorId).AnyAsync(x => x.Kind == ActorKind.User, ct))
            throw Denied();
        operation.RecordActor();
    }

    public Task RequireDeclaredAsync(CancellationToken ct) => operation.Descriptor switch
    {
        { Resource: OperationResource.Tenant } declared => RequireTenantAsync(declared.RequiredPermissions.Tenant, ct),
        { Resource: OperationResource.Repository } declared => RequireRepositoryAsync(operation.RepositoryTarget, declared.RequiredPermissions.Repository, ct),
        _ => throw new InvalidOperationException("The current operation declares no tenant or repository check.")
    };

    private static OperationFailure Denied() => new(FailureCode.PermissionDenied, "Current product access is required.");
}
