using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Search.Scope;
using Corfedo.Features.Search.State;
using Corfedo.Runtime.Authorization;

namespace Corfedo.Features.Tests.Search.Scope;

[Trait("Category", "Unit")]
public sealed class TenantAuthorizationEvaluationTests
{
    private static readonly Guid Tenant = Guid.NewGuid();

    // A repository's permissions are the OR of base, direct and every group grant; the delegated ceiling and selection then narrow them.
    [Fact]
    public void Grants_combine_across_paths_before_the_ceiling_and_selection_apply()
    {
        var actor = Guid.NewGuid(); var group = Guid.NewGuid();
        var snapshot = new TenantAuthorization(Rows(3, [Member(actor, RepositoryPermissions.None)],
            actorGrants: [Grant(actor, 1, RepositoryRole.Reader), Grant(actor, 2, RepositoryRole.Reader)],
            groupGrants: [Grant(group, 1, RepositoryRole.Maintainer)], groupMembers: [new() { GroupId = group, ActorId = actor }]));
        var caller = Caller(actor);
        Assert.Equal([1L, 2L], snapshot.Evaluate(caller, RepositoryPermissions.CodeRead).Permissions.RepositoryIds);
        Assert.Equal([1L], snapshot.Evaluate(caller, RepositoryPermissions.IndexingWrite).Permissions.RepositoryIds);
        Assert.Empty(snapshot.Evaluate(caller with { Permissions = new() { Repository = RepositoryPermissions.CodeRead } },
            RepositoryPermissions.IndexingWrite).Permissions.RepositoryIds);
        Assert.Equal([2L], snapshot.Evaluate(caller with { Selection = Only(2, 3) }, RepositoryPermissions.CodeRead).Permissions.RepositoryIds);
        Assert.Empty(snapshot.Evaluate(caller, RepositoryPermissions.ActiveAll).Permissions.Names);
    }

    // Base permissions covering the requirement select the shared table; a selection narrows it without per-actor storage.
    [Fact]
    public void Covering_base_permissions_use_the_shared_repository_table()
    {
        var actor = Guid.NewGuid();
        var snapshot = new TenantAuthorization(Rows(5, [Member(actor, RoleExpansion.Of(RepositoryRole.Reader))]));
        var all = snapshot.Evaluate(Caller(actor), RepositoryPermissions.CodeRead).Permissions;
        Assert.Same(snapshot.RepositoryIds, all.RepositoryIds); Assert.Same(snapshot.Repositories, all.Names);
        var selected = snapshot.Evaluate(Caller(actor) with { Selection = Only(2, 4, 9) }, RepositoryPermissions.CodeRead).Permissions;
        Assert.Equal([2L, 4L], selected.RepositoryIds); Assert.Equal(["owner/2", "owner/4"], selected.Names.Select(x => x.Name));
    }

    // Unknown actors, other tenants and grants on repositories outside the active table grant nothing.
    [Fact]
    public void Absent_actors_and_inactive_repositories_are_not_authorized()
    {
        var actor = Guid.NewGuid();
        var snapshot = new TenantAuthorization(Rows(2, [Member(actor, RepositoryPermissions.None)], actorGrants: [Grant(actor, 7, RepositoryRole.Admin)]));
        Assert.Empty(snapshot.Evaluate(Caller(actor), RepositoryPermissions.MetadataRead).Permissions.RepositoryIds);
        Assert.Equal(FailureCode.PermissionDenied, Assert.Throws<OperationFailure>(() => snapshot.Evaluate(Caller(Guid.NewGuid()), RepositoryPermissions.CodeRead)).Code);
        Assert.Equal(FailureCode.PermissionDenied, Assert.Throws<OperationFailure>(() =>
            snapshot.Evaluate(Caller(actor) with { TenantId = Guid.NewGuid() }, RepositoryPermissions.CodeRead)).Code);
    }

    // 400 actors over 10,000 repositories: 100 base readers, 300 members with 20 direct grants each, in ten groups of 500 grants.
    [Fact]
    public void Four_hundred_actors_over_ten_thousand_repositories_stay_compact()
    {
        const int repositories = 10_000;
        var actors = Enumerable.Range(0, 400).Select(_ => Guid.NewGuid()).ToArray();
        var groups = Enumerable.Range(0, 10).Select(_ => Guid.NewGuid()).ToArray();
        // The bound applies to the snapshot's own estimate. Forced collections would measure the shared process heap and pause every
        // concurrent test in it.
        var snapshot = Build(actors, groups);
        TestContext.Current.TestOutputHelper?.WriteLine($"Estimated {snapshot.Bytes} bytes.");
        Assert.Equal(repositories, snapshot.Evaluate(Caller(actors[0]), RepositoryPermissions.CodeRead).Permissions.RepositoryIds.Count);
        var member = snapshot.Evaluate(Caller(actors[100]), RepositoryPermissions.CodeRead).Permissions;
        var granted = Enumerable.Range(0, 20).Select(j => 1L + j * 101 % repositories).Concat(Enumerable.Range(1, 500).Select(id => (long)id)).Distinct().Order();
        Assert.Equal(granted, member.RepositoryIds);
        Assert.Equal(500, snapshot.Evaluate(Caller(actors[100]), RepositoryPermissions.IndexingWrite).Permissions.RepositoryIds.Count);
        Assert.InRange(snapshot.Bytes, 1, 8L * 1024 * 1024);
    }

    private static TenantAuthorization Build(Guid[] actors, Guid[] groups) => new(Rows(10_000,
        actors.Select((actor, i) => Member(actor, i < 100 ? RoleExpansion.Of(RepositoryRole.Reader) : RepositoryPermissions.None)).ToArray(),
        actorGrants: actors.Skip(100).SelectMany((actor, i) => Enumerable.Range(0, 20)
            .Select(j => Grant(actor, 1 + (i * 37 + j * 101) % 10_000, RepositoryRole.Reader))).ToArray(),
        groupGrants: groups.SelectMany((group, i) => Enumerable.Range(0, 500).Select(j => Grant(group, 1 + i * 500 + j, RepositoryRole.Maintainer))).ToArray(),
        groupMembers: actors.Skip(100).Select((actor, i) => new GroupMemberRow { GroupId = groups[i % groups.Length], ActorId = actor }).ToArray()));

    private static InvocationAuthority Caller(Guid actor) => new()
    {
        TenantId = Tenant, ActorId = actor, Permissions = DelegatedPermissions.ActiveAll, Selection = ResourceSelection.All,
        ValidUntil = DateTimeOffset.UtcNow.AddMinutes(1), ContinuityId = Guid.NewGuid(),
        Provenance = new() { CorrelationId = Guid.NewGuid(), Channel = InvocationChannel.Api, Origin = InvocationChannel.Api, CredentialReference = Guid.NewGuid() }
    };

    private static ResourceSelection Only(params long[] ids) =>
        new() { Repositories = new() { Mode = ResourceSelectionMode.Only, Ids = ids } };

    private static ProductAccess Member(Guid actor, RepositoryPermissions repository) => new()
    {
        TenantId = Tenant, ActorId = actor, TenantName = "Tenant", AccessRevision = 1, SecurityRevision = 1, MemberRevision = 1,
        TenantPermissions = TenantPermissions.None, RepositoryPermissions = repository
    };

    private static RepositoryGrantRow Grant(Guid principal, long repository, RepositoryRole role) =>
        new() { Principal = principal, RepositoryId = repository, Role = role };

    private static TenantAuthorizationRows Rows(int repositories, ProductAccess[] actors, RepositoryGrantRow[]? actorGrants = null,
        RepositoryGrantRow[]? groupGrants = null, GroupMemberRow[]? groupMembers = null) => new()
    {
        TenantId = Tenant, AccessRevision = 1, CatalogueRevision = 1, Actors = actors, Members = actors.Select(x => x.ActorId).ToArray(), ActorGrants = actorGrants ?? [],
        GroupGrants = groupGrants ?? [], GroupMembers = groupMembers ?? [], Contexts = [],
        Repositories = Enumerable.Range(1, repositories).Select(id => new AuthorizedRepositoryName
        {
            RepositoryId = id, Provider = "GitHub", ForgeOrigin = "https://github.com", Name = "owner/" + id, IndexingEnabled = true
        }).ToArray()
    };
}
