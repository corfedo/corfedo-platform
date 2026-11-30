using Corfedo.Contracts.Authorization;

namespace Corfedo.Contracts.Repositories;

/// <summary>The permissions a repository listing can be limited to: identifying a repository, or reading its code, dependencies or security findings.</summary>
public static class RepositoryPermissionFilter
{
    public static bool Listable(RepositoryPermissions permission) => permission is RepositoryPermissions.MetadataRead or RepositoryPermissions.CodeRead
        or RepositoryPermissions.DependenciesRead or RepositoryPermissions.SecurityRead;
}
