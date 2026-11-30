using System.Collections.Frozen;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Identity;

namespace Corfedo.Identity.ClientConnections;

public static class OAuthPermissionMapping
{
    private static readonly FrozenDictionary<string, DelegatedPermissions> Scopes =
        new Dictionary<string, DelegatedPermissions>(StringComparer.Ordinal)
        {
            [ClientScopes.RepositoriesCodeRead] = new() { Repository = RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead },
            // Repository details come with every repository read, as with code read.
            [ClientScopes.RepositoriesDependenciesRead] = new() { Repository = RepositoryPermissions.MetadataRead | RepositoryPermissions.DependenciesRead },
            [ClientScopes.RepositoriesSecurityRead] = new() { Repository = RepositoryPermissions.MetadataRead | RepositoryPermissions.SecurityRead },
            [ClientScopes.AiInvoke] = new() { Tenant = TenantPermissions.AiInvoke | TenantPermissions.ConversationsRead | TenantPermissions.ConversationsWrite },
            [ClientScopes.ContextsRead] = new() { Tenant = TenantPermissions.SavedContextsRead },
            [ClientScopes.ContextsWrite] = new() { Tenant = TenantPermissions.SavedContextsWrite },
            [ClientScopes.WorkspaceContextsWrite] = new() { Tenant = TenantPermissions.WorkspaceContextsWrite }
        }.ToFrozenDictionary(StringComparer.Ordinal);

    public static DelegatedPermissions Map(IEnumerable<string> scopes) => scopes.Aggregate(DelegatedPermissions.None,
        (permissions, scope) => Scopes.TryGetValue(scope, out var mapped) ? permissions.Union(mapped) : permissions);
}
