using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Authorization;

[MessagePackObject]
public sealed record DelegatedPermissions
{
    private RepositoryPermissions _repository;
    private TenantPermissions _tenant;

    [Key(0)] public RepositoryPermissions Repository
    {
        get => _repository;
        init => _repository = value
            | ((value & RepositoryPermissions.IndexingWrite) != 0 ? RepositoryPermissions.IndexingRead : 0)
            | ((value & RepositoryPermissions.SecurityWrite) != 0 ? RepositoryPermissions.SecurityRead : 0);
    }

    [Key(1)] public TenantPermissions Tenant
    {
        get => _tenant;
        init => _tenant = value
            | ((value & TenantPermissions.MembersWrite) != 0 ? TenantPermissions.MembersRead : 0)
            | ((value & TenantPermissions.SourcesWrite) != 0 ? TenantPermissions.SourcesRead : 0)
            | ((value & TenantPermissions.ClientApplicationsWrite) != 0 ? TenantPermissions.ClientApplicationsRead : 0)
            | ((value & TenantPermissions.SearchHistoryWrite) != 0 ? TenantPermissions.SearchHistoryRead : 0)
            | ((value & TenantPermissions.ConversationsWrite) != 0 ? TenantPermissions.ConversationsRead : 0)
            | ((value & (TenantPermissions.SavedContextsWrite | TenantPermissions.WorkspaceContextsWrite)) != 0 ? TenantPermissions.SavedContextsRead : 0);
    }

    public static DelegatedPermissions None { get; } = new();
    public static DelegatedPermissions ActiveAll { get; } = new()
    {
        Repository = RepositoryPermissions.ActiveAll,
        Tenant = TenantPermissions.ActiveAll
    };

    public void Validate()
    {
        if ((Repository & ~KnownRepository) != 0 || (Tenant & ~KnownTenant) != 0)
            throw new OperationFailure(FailureCode.Unauthenticated, "Unknown delegated permission bits.");
    }

    public bool Includes(DelegatedPermissions required) =>
        (Repository & required.Repository) == required.Repository
        && (Tenant & required.Tenant) == required.Tenant;

    public DelegatedPermissions Union(DelegatedPermissions other) => new()
    {
        Repository = Repository | other.Repository,
        Tenant = Tenant | other.Tenant
    };

    public DelegatedPermissions Intersect(DelegatedPermissions other) => new()
    {
        Repository = Repository & other.Repository,
        Tenant = Tenant & other.Tenant
    };

    private const RepositoryPermissions KnownRepository = RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead
        | RepositoryPermissions.DependenciesRead | RepositoryPermissions.SecurityRead | RepositoryPermissions.SecurityWrite
        | RepositoryPermissions.IndexingRead | RepositoryPermissions.IndexingWrite | RepositoryPermissions.AdministrationRead
        | RepositoryPermissions.AdministrationWrite;

    private const TenantPermissions KnownTenant = TenantPermissions.MembersRead | TenantPermissions.MembersWrite
        | TenantPermissions.GroupsRead | TenantPermissions.GroupsWrite
        | TenantPermissions.SignInRead | TenantPermissions.SignInWrite | TenantPermissions.SettingsRead | TenantPermissions.SettingsWrite
        | TenantPermissions.SourcesRead | TenantPermissions.SourcesWrite | TenantPermissions.ClientApplicationsRead | TenantPermissions.ClientApplicationsWrite
        | TenantPermissions.ServiceAccountsRead | TenantPermissions.ServiceAccountsWrite | TenantPermissions.IntegrationsRead | TenantPermissions.IntegrationsWrite
        | TenantPermissions.AiInvoke | TenantPermissions.AiManage | TenantPermissions.AuditRead | TenantPermissions.UsageRead
        | TenantPermissions.SearchHistoryRead | TenantPermissions.SearchHistoryWrite | TenantPermissions.SavedContextsRead | TenantPermissions.SavedContextsWrite
        | TenantPermissions.ConversationsRead | TenantPermissions.ConversationsWrite | TenantPermissions.SearchDiagnosticsRead
        | TenantPermissions.AgentTracesRead | TenantPermissions.WorkspaceContextsWrite | TenantPermissions.DirectoryRead;
}
