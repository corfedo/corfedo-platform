using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Authorization;

namespace Corfedo.Runtime.Tests.Authorization;

[Trait("Category", "Unit")]
public sealed class PermissionContractTests
{
    [Fact]
    public void Active_permissions_exclude_deferred_operations()
    {
        Assert.Equal(511UL, (ulong)RepositoryPermissions.ActiveAll);
        Assert.Equal(8_585_478_095UL, (ulong)TenantPermissions.ActiveAll);
        DelegatedPermissions.ActiveAll.Validate();
    }

    [Fact]
    public void Every_active_repository_role_expands_to_its_exact_permissions()
    {
        var reader = RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead | RepositoryPermissions.DependenciesRead
            | RepositoryPermissions.SecurityRead | RepositoryPermissions.IndexingRead;
        Assert.Equal(reader, RoleExpansion.Of(RepositoryRole.Reader));
        Assert.Equal(reader | RepositoryPermissions.IndexingWrite | RepositoryPermissions.SecurityWrite | RepositoryPermissions.AdministrationRead,
            RoleExpansion.Of(RepositoryRole.Maintainer));
        Assert.Equal(RepositoryPermissions.ActiveAll, RoleExpansion.Of(RepositoryRole.Admin));
        Assert.Equal(reader | RepositoryPermissions.SecurityWrite, RoleExpansion.Of(RepositoryRole.Triage));
        Assert.Equal(RepositoryPermissions.MetadataRead | RepositoryPermissions.DependenciesRead | RepositoryPermissions.SecurityRead,
            RoleExpansion.Of(RepositoryRole.SecurityReader));
        Assert.Equal(RepositoryPermissions.None, RoleExpansion.Of((RepositoryRole)99));
    }

    [Fact]
    public void Every_active_tenant_role_expands_without_deferred_permissions()
    {
        Assert.Equal(new DelegatedPermissions { Tenant = TenantPermissions.MembersRead | TenantPermissions.MembersWrite
            | TenantPermissions.GroupsRead | TenantPermissions.GroupsWrite
            | TenantPermissions.ClientApplicationsRead | TenantPermissions.ClientApplicationsWrite
            | TenantPermissions.ServiceAccountsRead | TenantPermissions.ServiceAccountsWrite | TenantPermissions.SignInRead | TenantPermissions.DirectoryRead },
            RoleExpansion.Of(TenantRole.AccessManager));
        Assert.Equal(new DelegatedPermissions { Tenant = TenantPermissions.SourcesRead | TenantPermissions.SourcesWrite,
            Repository = RepositoryPermissions.ActiveAll }, RoleExpansion.Of(TenantRole.RepositoryAdministrator));
        Assert.Equal(new DelegatedPermissions { Repository = RoleExpansion.Of(RepositoryRole.Reader) }, RoleExpansion.Of(TenantRole.RepositoryReader));
        Assert.Equal(new DelegatedPermissions { Repository = RepositoryPermissions.MetadataRead | RepositoryPermissions.DependenciesRead
            | RepositoryPermissions.SecurityRead | RepositoryPermissions.SecurityWrite }, RoleExpansion.Of(TenantRole.SecurityManager));
        Assert.Equal(new DelegatedPermissions { Tenant = TenantPermissions.AiManage | TenantPermissions.AgentTracesRead | TenantPermissions.DirectoryRead },
            RoleExpansion.Of(TenantRole.AiAdministrator));
        Assert.Equal(new DelegatedPermissions { Tenant = TenantPermissions.AuditRead | TenantPermissions.DirectoryRead }, RoleExpansion.Of(TenantRole.AuditReader));
        Assert.Equal(new DelegatedPermissions { Tenant = TenantPermissions.IntegrationsRead | TenantPermissions.IntegrationsWrite },
            RoleExpansion.Of(TenantRole.IntegrationAdministrator));
        Assert.Equal(DelegatedPermissions.None, RoleExpansion.Of((TenantRole)99));
    }

    [Fact]
    public void Only_humans_receive_base_or_administrator_permissions()
    {
        Assert.Equal(RoleExpansion.Of(RepositoryRole.Reader), RoleExpansion.Of(BaseRepositoryRole.Reader, ActorKind.User));
        Assert.Equal(RepositoryPermissions.None, RoleExpansion.Of(BaseRepositoryRole.Reader, ActorKind.ServiceAccount));
        Assert.Equal(RepositoryPermissions.None, RoleExpansion.Of(BaseRepositoryRole.None, ActorKind.User));
        Assert.Equal(DelegatedPermissions.ActiveAll, RoleExpansion.Of(MembershipRole.Administrator, ActorKind.User));
        Assert.Equal(DelegatedPermissions.None, RoleExpansion.Of(MembershipRole.Administrator, ActorKind.ServiceAccount));
        Assert.Equal(DelegatedPermissions.None, RoleExpansion.Of(MembershipRole.Member, ActorKind.System));
        var member = new DelegatedPermissions { Tenant = TenantPermissions.SearchHistoryRead | TenantPermissions.SearchHistoryWrite
            | TenantPermissions.SavedContextsRead | TenantPermissions.SavedContextsWrite | TenantPermissions.ConversationsRead | TenantPermissions.ConversationsWrite | TenantPermissions.AiInvoke };
        Assert.Equal(member, RoleExpansion.Of(MembershipRole.Member, ActorKind.User));
        Assert.Equal(member, RoleExpansion.Of(MembershipRole.Member, ActorKind.ServiceAccount));
    }

    [Fact]
    public void Delegation_requires_all_bits_and_write_includes_only_its_category_read()
    {
        var write = new DelegatedPermissions { Repository = RepositoryPermissions.IndexingWrite, Tenant = TenantPermissions.MembersWrite };
        Assert.True(write.Includes(new() { Repository = RepositoryPermissions.IndexingRead, Tenant = TenantPermissions.MembersRead }));
        Assert.True(new DelegatedPermissions { Repository = RepositoryPermissions.SecurityWrite }.Includes(new() { Repository = RepositoryPermissions.SecurityRead }));
        Assert.False(new DelegatedPermissions { Repository = RepositoryPermissions.SecurityWrite }.Includes(new() { Repository = RepositoryPermissions.CodeRead }));
        Assert.False(write.Includes(new() { Repository = RepositoryPermissions.CodeRead }));
        Assert.False(write.Includes(new() { Repository = RepositoryPermissions.IndexingRead, Tenant = TenantPermissions.GroupsRead }));
        Assert.False(new DelegatedPermissions { Repository = RepositoryPermissions.IndexingRead }.Includes(write));
        Assert.Equal(write, DelegatedPermissions.ActiveAll.Intersect(write));
        Assert.Equal(TenantPermissions.SavedContextsWrite | TenantPermissions.SavedContextsRead,
            new DelegatedPermissions { Tenant = TenantPermissions.SavedContextsWrite }.Tenant);
        Assert.Equal(TenantPermissions.WorkspaceContextsWrite | TenantPermissions.SavedContextsRead,
            new DelegatedPermissions { Tenant = TenantPermissions.WorkspaceContextsWrite }.Tenant);
        Assert.Equal(write, DelegatedPermissions.None.Union(write));
    }

    [Fact]
    public void Unknown_permission_bits_fail_closed_in_every_family()
    {
        foreach (var delegation in new DelegatedPermissions[]
        {
            new() { Repository = (RepositoryPermissions)(1UL << 63) },
            new() { Tenant = (TenantPermissions)(1UL << 63) },
            // Reserved bits stay unknown.
            new() { Tenant = (TenantPermissions)(1UL << 4) }
        }) Assert.Equal(FailureCode.Unauthenticated, Assert.Throws<OperationFailure>(delegation.Validate).Code);
    }

    [Fact]
    public void Selection_copies_sorts_and_deduplicates_without_widening_empty_only()
    {
        long[] input = [3, 1, 3];
        var selection = new ResourceKindSelection { Mode = ResourceSelectionMode.Only, Ids = input };
        input[1] = 99;
        Assert.Equal(new long[] { 1, 3 }, selection.Ids);
        Assert.False(selection.Contains(99));
        Assert.Throws<NotSupportedException>(() => ((IList<long>)selection.Ids)[0] = 99);
        Assert.False(new ResourceKindSelection { Mode = ResourceSelectionMode.Only, Ids = [] }.Contains(1));
        Assert.True(ResourceKindSelection.All.Contains(1));
        Assert.False(ResourceKindSelection.All.Contains(0));
        ResourceSelection.All.Validate();
    }

    [Fact]
    public void Selection_rejects_unknown_modes_unbounded_nonpositive_and_inconsistent_input()
    {
        Assert.Throws<OperationFailure>(() => new ResourceKindSelection { Mode = (ResourceSelectionMode)99, Ids = [] }.Validate());
        Assert.Throws<OperationFailure>(() => new ResourceKindSelection { Mode = ResourceSelectionMode.All, Ids = [1] }.Validate());
        Assert.Throws<OperationFailure>(() => new ResourceKindSelection { Mode = ResourceSelectionMode.Only, Ids = [0] });
        Assert.Throws<OperationFailure>(() => new ResourceKindSelection { Mode = ResourceSelectionMode.Only, Ids = [-1] });
        Assert.Throws<OperationFailure>(() => new ResourceKindSelection { Mode = ResourceSelectionMode.Only, Ids = new long[10_001] });
        new ResourceKindSelection { Mode = ResourceSelectionMode.Only, Ids = Enumerable.Range(1, 10_000).Select(x => (long)x).ToArray() }.Validate();
        Assert.Throws<OperationFailure>(() => new ResourceSelection { Repositories = null! }.Validate());
    }
}
