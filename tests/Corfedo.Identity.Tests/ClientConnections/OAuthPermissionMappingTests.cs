using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Identity;
using Corfedo.Identity.ClientConnections;

namespace Corfedo.Identity.Tests.ClientConnections;

[Trait("Category", "Unit")]
public sealed class OAuthPermissionMappingTests
{
    [Fact]
    public void Category_scopes_grant_only_repository_permissions()
    {
        var permissions = OAuthPermissionMapping.Map([ClientScopes.RepositoriesCodeRead, "offline_access"]);
        Assert.Equal(RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead, permissions.Repository);
        Assert.Equal(TenantPermissions.None, permissions.Tenant);
    }

    // Every repository scope includes repository details.
    [Fact]
    public void Dependency_and_security_scopes_include_repository_details()
    {
        Assert.Equal(RepositoryPermissions.MetadataRead | RepositoryPermissions.DependenciesRead,
            OAuthPermissionMapping.Map([ClientScopes.RepositoriesDependenciesRead]).Repository);
        Assert.Equal(RepositoryPermissions.MetadataRead | RepositoryPermissions.SecurityRead, OAuthPermissionMapping.Map([ClientScopes.RepositoriesSecurityRead]).Repository);
    }

    // Context scopes grant only their tenant permission; each write scope includes reading contexts.
    [Fact]
    public void Context_scopes_grant_their_tenant_permissions()
    {
        Assert.Equal(new DelegatedPermissions { Tenant = TenantPermissions.SavedContextsRead }, OAuthPermissionMapping.Map([ClientScopes.ContextsRead]));
        Assert.Equal(TenantPermissions.SavedContextsRead | TenantPermissions.SavedContextsWrite, OAuthPermissionMapping.Map([ClientScopes.ContextsWrite]).Tenant);
        Assert.Equal(TenantPermissions.SavedContextsRead | TenantPermissions.WorkspaceContextsWrite,
            OAuthPermissionMapping.Map([ClientScopes.WorkspaceContextsWrite]).Tenant);
    }

    [Fact]
    public void Tenant_permission_names_and_unknown_scopes_cannot_grant_tenant_authority()
    {
        var scopes = Enum.GetNames<TenantPermissions>().Concat([
            "corfedo:service-accounts:read", "corfedo:service-accounts:write", "corfedo:access:write",
            "ServiceAccountsRead", "ServiceAccountsWrite", "openid", "*"
        ]);
        Assert.Equal(DelegatedPermissions.None, OAuthPermissionMapping.Map(scopes));
        Assert.Equal(TenantPermissions.None, OAuthPermissionMapping.Map(scopes.Append(ClientScopes.RepositoriesCodeRead)).Tenant);
    }
}
