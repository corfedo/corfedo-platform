using Corfedo.Contracts.Access;

namespace Corfedo.Contracts.Authorization;

public interface IApplicationAccess
{
    /// <summary>
    /// Whether the caller's credential delegates every one of <paramref name="permissions"/>. This reads the credential's ceiling only: it
    /// does not check the actor's entitlements and does not satisfy the operation's declared check.
    /// </summary>
    bool Delegates(RepositoryPermissions permissions);
    /// <summary>
    /// Whether the caller's credential delegates <paramref name="permissions"/> on every repository, current and future, which requires an
    /// unrestricted repository selection. Ceiling only, as for <see cref="Delegates"/>.
    /// </summary>
    bool DelegatesAllRepositories(RepositoryPermissions permissions);
    IQueryable<RepositoryAccessSnapshot> Repositories(RepositoryPermissions required);
    /// <summary>
    /// Whether <see cref="Repositories"/> with <paramref name="required"/> would return every active repository of the tenant: the credential
    /// delegates the permissions on every repository and the actor's entitlements include them on each. Reads one row without
    /// materialising the repositories.
    /// </summary>
    Task<bool> CoversAllRepositoriesAsync(RepositoryPermissions required, CancellationToken ct);
    Task<RepositoryAccessSnapshot> RequireRepositoryAsync(long repositoryId, RepositoryPermissions required, CancellationToken ct);
    Task<TenantAccessSnapshot> RequireTenantAsync(TenantPermissions required, CancellationToken ct);
    /// <summary>Requires the caller to hold the permissions tenant roles confer: tenant permissions and repository permissions on every repository.</summary>
    Task RequireTenantRolePermissionsAsync(DelegatedPermissions permissions, CancellationToken ct);
    /// <summary>Requires the caller to be a user actor of the installation; workspace admission needs no membership.</summary>
    Task RequireUserIdentityAsync(CancellationToken ct);
    /// <summary>Checks the current operation's declared tenant or repository requirement; handlers with a locked check call it after their lock.</summary>
    Task RequireDeclaredAsync(CancellationToken ct);
}
