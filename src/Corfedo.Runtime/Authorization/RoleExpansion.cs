using Corfedo.Contracts.Authorization;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;

namespace Corfedo.Runtime.Authorization;

public static class RoleExpansion
{
    public static RepositoryPermissions Of(RepositoryRole role) => role switch
    {
        RepositoryRole.Reader => RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead | RepositoryPermissions.DependenciesRead
            | RepositoryPermissions.SecurityRead | RepositoryPermissions.IndexingRead,
        RepositoryRole.Maintainer => Of(RepositoryRole.Reader) | RepositoryPermissions.IndexingWrite | RepositoryPermissions.SecurityWrite
            | RepositoryPermissions.AdministrationRead,
        RepositoryRole.Admin => RepositoryPermissions.ActiveAll,
        RepositoryRole.Triage => Of(RepositoryRole.Reader) | RepositoryPermissions.SecurityWrite,
        RepositoryRole.SecurityReader => RepositoryPermissions.MetadataRead | RepositoryPermissions.DependenciesRead | RepositoryPermissions.SecurityRead,
        _ => RepositoryPermissions.None
    };

    public static DelegatedPermissions Of(TenantRole role) => role switch
    {
        TenantRole.AccessManager => new() { Tenant = TenantPermissions.MembersRead | TenantPermissions.MembersWrite
            | TenantPermissions.GroupsRead | TenantPermissions.GroupsWrite
            | TenantPermissions.ClientApplicationsRead | TenantPermissions.ClientApplicationsWrite
            | TenantPermissions.ServiceAccountsRead | TenantPermissions.ServiceAccountsWrite | TenantPermissions.SignInRead
            | TenantPermissions.DirectoryRead },
        TenantRole.RepositoryAdministrator => new() { Repository = Of(RepositoryRole.Admin),
            Tenant = TenantPermissions.SourcesRead | TenantPermissions.SourcesWrite },
        TenantRole.RepositoryReader => new() { Repository = Of(RepositoryRole.Reader) },
        TenantRole.SecurityManager => new() { Repository = Of(RepositoryRole.SecurityReader) | RepositoryPermissions.SecurityWrite },
        // Holders may also use every AI profile; profile availability checks the role itself.
        TenantRole.AiAdministrator => new() { Tenant = TenantPermissions.AiManage | TenantPermissions.AgentTracesRead | TenantPermissions.DirectoryRead },
        TenantRole.AuditReader => new() { Tenant = TenantPermissions.AuditRead | TenantPermissions.DirectoryRead },
        TenantRole.IntegrationAdministrator => new() { Tenant = TenantPermissions.IntegrationsRead | TenantPermissions.IntegrationsWrite },
        _ => DelegatedPermissions.None
    };

    public static DelegatedPermissions Of(MembershipRole role, ActorKind kind) => (role, kind) switch
    {
        (MembershipRole.Administrator, ActorKind.User) => DelegatedPermissions.ActiveAll,
        (MembershipRole.Member, ActorKind.User or ActorKind.ServiceAccount) => new()
        {
            Tenant = TenantPermissions.SearchHistoryRead | TenantPermissions.SearchHistoryWrite
                | TenantPermissions.SavedContextsRead | TenantPermissions.SavedContextsWrite
                | TenantPermissions.ConversationsRead | TenantPermissions.ConversationsWrite | TenantPermissions.AiInvoke
        },
        _ => DelegatedPermissions.None
    };

    public static RepositoryPermissions Of(BaseRepositoryRole role, ActorKind kind) => (role, kind) switch
    {
        (BaseRepositoryRole.Reader, ActorKind.User) => Of(RepositoryRole.Reader),
        _ => RepositoryPermissions.None
    };

}
