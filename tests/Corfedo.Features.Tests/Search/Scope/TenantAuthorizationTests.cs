using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Execution;
using Corfedo.Features.Search.State;
using Corfedo.Runtime.Authorization;
using Corfedo.Runtime.Snapshots;
using Corfedo.Testing.Changes;
using Corfedo.Testing.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Corfedo.Features.Tests.Search.Scope;

[Trait("Category", "Integration")]
public sealed class TenantAuthorizationTests
{
    private static readonly RepositoryPermissions[] Required =
        [RepositoryPermissions.MetadataRead, RepositoryPermissions.CodeRead, RepositoryPermissions.IndexingWrite, RepositoryPermissions.SecurityRead,
            RepositoryPermissions.SecurityWrite, RepositoryPermissions.ActiveAll];

    // Every actor kind, membership state, base role, tenant role, direct and group grant, ceiling and selection evaluates exactly as the
    // transactional queries: the same repositories with the same permissions, and the covers-all check where the snapshot reports the whole tenant.
    [Theory]
    [InlineData(BaseRepositoryRole.None)] [InlineData(BaseRepositoryRole.Reader)]
    public async Task Snapshot_evaluation_equals_the_transactional_access_queries(BaseRepositoryRole baseRole)
    {
        await using var identity = await IdentityFixture.CreateAsync();
        var world = await SeedAsync(identity, baseRole);
        var store = Store(identity);
        var snapshot = (await store.GetAsync(identity.Tenant, TestContext.Current.CancellationToken))!;
        var selections = new[] { ResourceKindSelection.All,
            new ResourceKindSelection { Mode = ResourceSelectionMode.Only, Ids = [world.Repositories[1], world.Repositories[2], world.Repositories[4], 999_999] } };
        var ceilings = new[] { RepositoryPermissions.ActiveAll, RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead };
        var evaluated = 0;
        foreach (var actor in world.Actors)
        {
            await using var db = TenantDb(identity, actor);
            var expected = await ProductAccessQueries.Members(db, identity.Tenant, actor).SingleOrDefaultAsync(TestContext.Current.CancellationToken);
            var rows = await ProductAccessQueries.Repositories(db, identity.Tenant, actor).ToArrayAsync(TestContext.Current.CancellationToken);
            // Personal contexts, then the workspace contexts, each in ID order.
            var contexts = await db.SavedRepositoryContexts.Where(x => x.ActorId == actor || x.ActorId == null).OrderBy(x => x.ActorId == null).ThenBy(x => x.ContextId)
                .Select(x => new { x.ContextId, x.Revision, Members = db.SavedContextRepositories.Where(m => m.ContextId == x.ContextId)
                    .OrderBy(m => m.RepositoryId).Select(m => m.RepositoryId).ToArray() }).ToArrayAsync(TestContext.Current.CancellationToken);
            foreach (var selection in selections)
                foreach (var ceiling in ceilings)
                    foreach (var required in Required)
                    {
                        var caller = identity.Authority with { ActorId = actor, Selection = new() { Repositories = selection },
                            Permissions = new() { Repository = ceiling, Tenant = TenantPermissions.ActiveAll } };
                        var access = new CurrentAuthorization(db, ActorOperation.Context(caller), new OperationAccess());
                        if (expected is null)
                        {
                            Assert.Equal(FailureCode.PermissionDenied, Assert.Throws<OperationFailure>(() => snapshot.Evaluate(caller, required)).Code);
                            Assert.False(await access.CoversAllRepositoriesAsync(required, TestContext.Current.CancellationToken));
                            continue;
                        }
                        var (product, permitted) = snapshot.Evaluate(caller, required);
                        Assert.Equal(expected, product);
                        var allowed = rows.Where(x => (x.Permissions & ceiling & required) == required && selection.Contains(x.RepositoryId))
                            .Select(x => x.RepositoryId).Order().ToArray();
                        Assert.Equal(allowed, permitted.RepositoryIds);
                        Assert.Equal(allowed, permitted.Names.Select(x => x.RepositoryId));
                        Assert.Equal(rows.Where(x => allowed.Contains(x.RepositoryId)).OrderBy(x => x.RepositoryId).Select(x => x.Name), permitted.Names.Select(x => x.Name));
                        Assert.Equal(contexts.Select(x => (x.ContextId, x.Revision, string.Join(',', x.Members))),
                            permitted.Contexts.Select(x => (x.ContextId, x.Revision, string.Join(',', x.RepositoryIds))));
                        Assert.Equal(rows.Where(x => allowed.Contains(x.RepositoryId)).OrderBy(x => x.RepositoryId).Select(x => (x.RepositoryId, x.Permissions & ceiling)),
                            snapshot.List(caller, required, null).Repositories.Select(x => (x.Repository.RepositoryId, x.Permissions)));
                        Assert.Equal(selection.Mode == ResourceSelectionMode.All && permitted.Whole,
                            await access.CoversAllRepositoriesAsync(required, TestContext.Current.CancellationToken));
                        evaluated++;
                    }
        }
        // Five admitted actors; the suspended and disabled ones are denied.
        Assert.Equal(5 * selections.Length * ceilings.Length * Required.Length, evaluated);
        // The fixture covers grants that reach a repository only through each path.
        var member = identity.Authority with { ActorId = world.Actors[1] };
        Assert.NotEmpty(snapshot.Evaluate(member, RepositoryPermissions.IndexingWrite).Permissions.RepositoryIds);
        Assert.NotEmpty(snapshot.Evaluate(identity.Authority with { ActorId = world.Actors[2] }, RepositoryPermissions.ActiveAll).Permissions.RepositoryIds);
    }

    // A tenant above the former query page size loads completely in one transaction; the repository table is shared by actors with full access.
    [Fact]
    public async Task Large_tenant_loads_completely_and_shares_its_repository_table()
    {
        await using var identity = await AccessTestData.AdministratorAsync();
        await using (var db = identity.TenantDb())
        {
            (await db.Memberships.SingleAsync(x => x.ActorId == identity.OtherActor, TestContext.Current.CancellationToken)).Role = MembershipRole.Administrator;
            db.AddRange(Enumerable.Range(1, 10001).Select(i => CatalogTestData.NewRepository(identity.Tenant, i.ToString())));
            await db.SaveAuthorityAsync();
        }
        var capture = new DatabaseCommandCapture();
        var snapshot = (await Store(identity, capture).GetAsync(identity.Tenant, TestContext.Current.CancellationToken))!;
        Assert.Equal(1, capture.TransactionStarts); Assert.Equal(1, capture.TransactionCommits); Assert.Equal(0, capture.TransactionRollbacks);
        Assert.Equal(10001, snapshot.RepositoryIds.Count);
        Assert.True(snapshot.RepositoryIds.SequenceEqual(snapshot.RepositoryIds.Order()));
        var first = snapshot.Evaluate(identity.Authority, RepositoryPermissions.CodeRead).Permissions;
        var second = snapshot.Evaluate(identity.Authority with { ActorId = identity.OtherActor }, RepositoryPermissions.CodeRead).Permissions;
        Assert.Same(first.Names, second.Names); Assert.Same(first.RepositoryIds, second.RepositoryIds);
        Assert.Throws<NotSupportedException>(() => ((IList<long>)first.RepositoryIds)[0] = 0);
    }

    // Names and indexing flags follow the catalogue; repositories leaving the active lifecycle disappear.
    [Fact]
    public async Task Catalogue_names_flags_and_lifecycle_are_current_after_reload()
    {
        await using var identity = await AccessTestData.AdministratorAsync();
        var ids = await AddRepositoriesAsync(identity, 2);
        var store = Store(identity);
        await using var replica = await ChangeFeedReplica.StartAsync(identity.Database.ConnectionString, store);
        Assert.Equal(["corfedo/1", "corfedo/2"], Names((await store.GetAsync(identity.Tenant, TestContext.Current.CancellationToken))!, identity.Authority));
        await using (var db = identity.TenantDb())
        {
            var first = await db.Repositories.SingleAsync(x => x.RepositoryId == ids[0], TestContext.Current.CancellationToken);
            first.CurrentName = "renamed/repository"; first.IndexingEnabled = false;
            (await db.Repositories.SingleAsync(x => x.RepositoryId == ids[1], TestContext.Current.CancellationToken)).Lifecycle = RepositoryLifecycle.Deleting;
            await db.SaveAuthorityAsync();
        }
        await Eventual.UntilAsync(async () => Names((await store.GetAsync(identity.Tenant, default))!, identity.Authority).SequenceEqual(["renamed/repository"]),
            "catalogue change applied");
        var current = (await store.GetAsync(identity.Tenant, TestContext.Current.CancellationToken))!;
        Assert.False(Assert.Single(current.Repositories).IndexingEnabled);
    }

    // Personal contexts stay private to their owner and workspace contexts reach every member; both keep empty contexts and complete
    // membership, and another tenant's contexts are excluded.
    [Fact]
    public async Task Saved_contexts_are_complete_private_and_tenant_scoped()
    {
        await using var identity = await AccessTestData.AdministratorAsync();
        var ids = await AddRepositoriesAsync(identity, 129);
        var members = Guid.Parse("00000000-0000-0000-0000-000000000001"); var (theirs, shared) = (Guid.NewGuid(), Guid.NewGuid());
        await using (var db = identity.TenantDb())
        {
            db.SavedRepositoryContexts.Add(new() { TenantId = identity.Tenant, ActorId = identity.Actor, ContextId = members, Name = "Members" });
            db.SavedRepositoryContexts.AddRange(Enumerable.Range(0, 128).Select(i => new SavedRepositoryContext
                { TenantId = identity.Tenant, ActorId = identity.Actor, ContextId = Guid.NewGuid(), Name = "Empty " + i }));
            db.SavedRepositoryContexts.Add(new() { TenantId = identity.Tenant, ActorId = identity.OtherActor, ContextId = theirs, Name = "Theirs" });
            db.SavedRepositoryContexts.Add(new() { TenantId = identity.Tenant, ContextId = shared, Name = "Shared" });
            db.SavedContextRepositories.AddRange(ids.Select(id => new SavedContextRepository { TenantId = identity.Tenant, ContextId = members, RepositoryId = id }));
            await db.SaveAuthorityAsync();
        }
        await using (var db = identity.TenantDb(identity.OtherTenant))
        {
            db.SavedRepositoryContexts.Add(new() { TenantId = identity.OtherTenant, ActorId = identity.Actor, ContextId = Guid.NewGuid(), Name = "Other tenant" });
            await db.SaveAuthorityAsync();
        }
        var snapshot = (await Store(identity).GetAsync(identity.Tenant, TestContext.Current.CancellationToken))!;
        var mine = snapshot.Evaluate(identity.Authority, RepositoryPermissions.CodeRead).Permissions.Contexts;
        Assert.Equal(130, mine.Count); Assert.Equal(members, mine[0].ContextId);
        Assert.Equal(ids, mine[0].RepositoryIds); Assert.Equal(1, mine[0].Revision);
        Assert.All(mine.Skip(1), x => Assert.Empty(x.RepositoryIds));
        Assert.DoesNotContain(mine, x => x.Name is "Other tenant" or "Theirs");
        Assert.Throws<NotSupportedException>(() => ((IList<long>)mine[0].RepositoryIds).Add(42));
        Assert.Equal((SavedContextOwner.Workspace, shared), (mine[^1].Owner, mine[^1].ContextId));
        Assert.All(mine.SkipLast(1), x => Assert.Equal(SavedContextOwner.Personal, x.Owner));
        // A member without repository permissions still sees its own and the workspace contexts; they never add a permission.
        var other = snapshot.Evaluate(identity.Authority with { ActorId = identity.OtherActor }, RepositoryPermissions.CodeRead).Permissions;
        Assert.Empty(other.RepositoryIds); Assert.Equal([theirs, shared], other.Contexts.Select(x => x.ContextId));
    }

    // Memory pressure evicts whole tenants without truncating them; a tenant above the limit is refused rather than partially stored.
    [Fact]
    public async Task Memory_limit_evicts_whole_tenants_and_refuses_an_oversized_one()
    {
        await using var identity = await AccessTestData.AdministratorAsync();
        await using (var db = identity.SystemDb())
        {
            db.Add(new TenantMembership { TenantId = identity.OtherTenant, ActorId = identity.OtherActor, Role = MembershipRole.Administrator });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await AddRepositoriesAsync(identity, 600, longNames: true);
        await using (var db = identity.TenantDb(identity.OtherTenant))
        {
            db.AddRange(Enumerable.Range(1, 600).Select(i =>
            { var row = CatalogTestData.NewRepository(identity.OtherTenant, "other" + i); row.CurrentName = new string('b', 500) + i; return row; }));
            await db.SaveAuthorityAsync();
        }
        var capture = new DatabaseCommandCapture();
        var store = Store(identity, capture, new() { MaximumBytes = 1024 * 1024 });
        var first = (await store.GetAsync(identity.Tenant, TestContext.Current.CancellationToken))!;
        var second = (await store.GetAsync(identity.OtherTenant, TestContext.Current.CancellationToken))!;
        Assert.Equal(600, first.RepositoryIds.Count); Assert.Equal(600, second.RepositoryIds.Count);
        Assert.Equal(600, first.Evaluate(identity.Authority, RepositoryPermissions.CodeRead).Permissions.RepositoryIds.Count);
        capture.Reset();
        var reloaded = (await store.GetAsync(identity.Tenant, TestContext.Current.CancellationToken))!;
        Assert.NotSame(first, reloaded); Assert.Equal(first.RepositoryIds, reloaded.RepositoryIds); Assert.NotEmpty(capture.Commands);
        await using (var db = identity.TenantDb())
        {
            db.SavedRepositoryContexts.AddRange(Enumerable.Range(0, 1500).Select(i => new SavedRepositoryContext
                { TenantId = identity.Tenant, ActorId = identity.Actor, ContextId = Guid.NewGuid(), Name = new string('a', 190) + i }));
            await db.SaveAuthorityAsync();
        }
        var oversized = Store(identity, options: new() { MaximumBytes = 1024 * 1024 });
        Assert.Equal(FailureCode.ResourceExhausted, (await Assert.ThrowsAsync<OperationFailure>(() => oversized.GetAsync(identity.Tenant, TestContext.Current.CancellationToken).AsTask())).Code);
    }

    private static string[] Names(TenantAuthorization snapshot, InvocationAuthority caller) =>
        snapshot.Evaluate(caller, RepositoryPermissions.CodeRead).Permissions.Names.Select(x => x.Name).ToArray();

    private static SnapshotStore<Guid, TenantAuthorization> Store(IdentityFixture identity, IInterceptor? interceptor = null, SnapshotStoreOptions? options = null)
    {
        var builder = new DbContextOptionsBuilder<CorfedoDbContext>(ProductDatabaseOptions.Create(identity.Database.ConnectionString));
        if (interceptor is not null) builder.AddInterceptors(interceptor);
        return new(TenantAuthorizationSource.Name, TenantAuthorizationSource.Kinds, new TenantAuthorizationSource(new(builder.Options), NullLogger<TenantAuthorizationSource>.Instance), options ?? new(), FeedClocks.Fresh(new() { Staleness = TimeSpan.FromMinutes(5) }), TimeProvider.System,
            NullLogger<SnapshotStore<Guid, TenantAuthorization>>.Instance);
    }

    private static CorfedoDbContext TenantDb(IdentityFixture identity, Guid actor) => new(ProductDatabaseOptions.Create(identity.Database.ConnectionString),
        new() { Kind = DatabaseAccessKind.Tenant, TenantId = identity.Tenant, ActorId = actor });

    private static async Task<long[]> AddRepositoriesAsync(IdentityFixture identity, int count, bool longNames = false)
    {
        await using var db = identity.TenantDb();
        var repositories = Enumerable.Range(1, count).Select(id => CatalogTestData.NewRepository(identity.Tenant, id.ToString())).ToArray();
        if (longNames) foreach (var repository in repositories) repository.CurrentName = new string('a', 500) + repository.ExternalRepositoryId;
        db.AddRange(repositories); await db.SaveAuthorityAsync(); return repositories.Select(x => x.RepositoryId).Order().ToArray();
    }

    private sealed record SeededTenant
    {
        public required long[] Repositories { get; init; }
        public required Guid[] Actors { get; init; }
    }

    // Repositories r0–r4 are active and r5 is deleting. Actors: administrator; member with direct grants (including on r5);
    // member with group and direct grants; service account with the reader tenant role through a group; suspended member;
    // disabled member; member of a deleted group. The member with direct grants also has grants and contexts in the other tenant.
    private static async Task<SeededTenant> SeedAsync(IdentityFixture identity, BaseRepositoryRole baseRole)
    {
        var actors = new[] { identity.Actor, identity.OtherActor, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var (administrator, direct, grouped, service, suspended, disabled) = (actors[0], actors[1], actors[2], actors[3], actors[4], actors[5]);
        var deletedGroupMember = Guid.NewGuid();
        actors = [.. actors, deletedGroupMember];
        var (readers, services, deleted) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using (var db = identity.SystemDb())
        {
            (await db.Tenants.IgnoreQueryFilters().SingleAsync(x => x.TenantId == identity.Tenant)).BaseRepositoryRole = baseRole;
            db.AddRange(new Actor { ActorId = grouped }, new Actor { ActorId = service, Kind = ActorKind.ServiceAccount },
                new Actor { ActorId = suspended }, new Actor { ActorId = disabled, State = ActorState.Disabled }, new Actor { ActorId = deletedGroupMember });
            await db.SaveChangesAsync();
        }
        await using var tenant = identity.TenantDb();
        var repositories = Enumerable.Range(0, 6).Select(i => CatalogTestData.NewRepository(identity.Tenant, "r" + i)).ToArray();
        repositories[5].Lifecycle = RepositoryLifecycle.Deleting;
        tenant.AddRange(repositories);
        await tenant.SaveChangesAsync();
        var r = repositories.Select(x => x.RepositoryId).ToArray();
        (await tenant.Memberships.SingleAsync(x => x.ActorId == administrator)).Role = MembershipRole.Administrator;
        tenant.AddRange(
            new TenantMembership { TenantId = identity.Tenant, ActorId = direct },
            new TenantMembership { TenantId = identity.Tenant, ActorId = grouped },
            new TenantMembership { TenantId = identity.Tenant, ActorId = service },
            new TenantMembership { TenantId = identity.Tenant, ActorId = suspended, State = MembershipState.Suspended },
            new TenantMembership { TenantId = identity.Tenant, ActorId = disabled },
            new TenantMembership { TenantId = identity.Tenant, ActorId = deletedGroupMember },
            new Group { TenantId = identity.Tenant, GroupId = readers, Name = "readers" },
            new Group { TenantId = identity.Tenant, GroupId = services, Name = "services" },
            new Group { TenantId = identity.Tenant, GroupId = deleted, Name = "deleted", IsDeleted = true },
            new GroupMember { TenantId = identity.Tenant, GroupId = readers, ActorId = grouped },
            new GroupMember { TenantId = identity.Tenant, GroupId = services, ActorId = service },
            new GroupMember { TenantId = identity.Tenant, GroupId = deleted, ActorId = deletedGroupMember },
            new TenantGroupGrant { TenantId = identity.Tenant, GroupId = services, Role = TenantRole.RepositoryReader },
            new TenantActorGrant { TenantId = identity.Tenant, ActorId = grouped, Role = TenantRole.SecurityManager },
            new RepositoryActorGrant { TenantId = identity.Tenant, ActorId = direct, RepositoryId = r[0], Role = RepositoryRole.Reader },
            new RepositoryActorGrant { TenantId = identity.Tenant, ActorId = direct, RepositoryId = r[1], Role = RepositoryRole.Maintainer },
            new RepositoryActorGrant { TenantId = identity.Tenant, ActorId = direct, RepositoryId = r[5], Role = RepositoryRole.Admin },
            new RepositoryActorGrant { TenantId = identity.Tenant, ActorId = direct, RepositoryId = r[3], Role = RepositoryRole.Triage },
            new RepositoryActorGrant { TenantId = identity.Tenant, ActorId = direct, RepositoryId = r[4], Role = RepositoryRole.SecurityReader },
            new RepositoryActorGrant { TenantId = identity.Tenant, ActorId = grouped, RepositoryId = r[2], Role = RepositoryRole.Maintainer },
            new RepositoryActorGrant { TenantId = identity.Tenant, ActorId = suspended, RepositoryId = r[0], Role = RepositoryRole.Admin },
            new RepositoryActorGrant { TenantId = identity.Tenant, ActorId = disabled, RepositoryId = r[0], Role = RepositoryRole.Admin },
            new RepositoryGroupGrant { TenantId = identity.Tenant, GroupId = readers, RepositoryId = r[1], Role = RepositoryRole.Admin },
            new RepositoryGroupGrant { TenantId = identity.Tenant, GroupId = readers, RepositoryId = r[2], Role = RepositoryRole.Reader },
            new RepositoryGroupGrant { TenantId = identity.Tenant, GroupId = readers, RepositoryId = r[3], Role = RepositoryRole.Reader },
            new RepositoryGroupGrant { TenantId = identity.Tenant, GroupId = services, RepositoryId = r[4], Role = RepositoryRole.Triage },
            new RepositoryGroupGrant { TenantId = identity.Tenant, GroupId = deleted, RepositoryId = r[3], Role = RepositoryRole.Admin });
        var (withMembers, workspace) = (Guid.NewGuid(), Guid.NewGuid());
        tenant.SavedRepositoryContexts.AddRange(
            new SavedRepositoryContext { TenantId = identity.Tenant, ActorId = direct, ContextId = withMembers, Name = "Selected" },
            new SavedRepositoryContext { TenantId = identity.Tenant, ActorId = direct, ContextId = Guid.NewGuid(), Name = "Empty" },
            new SavedRepositoryContext { TenantId = identity.Tenant, ActorId = grouped, ContextId = Guid.NewGuid(), Name = "Grouped" },
            new SavedRepositoryContext { TenantId = identity.Tenant, ContextId = workspace, Name = "Selected" });
        tenant.SavedContextRepositories.AddRange(new SavedContextRepository { TenantId = identity.Tenant, ContextId = withMembers, RepositoryId = r[0] },
            new SavedContextRepository { TenantId = identity.Tenant, ContextId = withMembers, RepositoryId = r[4] },
            new SavedContextRepository { TenantId = identity.Tenant, ContextId = workspace, RepositoryId = r[2] });
        await tenant.SaveChangesAsync();
        await using (var other = identity.TenantDb(identity.OtherTenant))
        {
            var foreign = CatalogTestData.NewRepository(identity.OtherTenant, "foreign");
            other.Add(foreign);
            other.Add(new TenantMembership { TenantId = identity.OtherTenant, ActorId = direct });
            await other.SaveChangesAsync();
            other.Add(new RepositoryActorGrant { TenantId = identity.OtherTenant, ActorId = direct, RepositoryId = foreign.RepositoryId, Role = RepositoryRole.Admin });
            other.SavedRepositoryContexts.Add(new() { TenantId = identity.OtherTenant, ActorId = direct, ContextId = Guid.NewGuid(), Name = "Foreign" });
            await other.SaveChangesAsync();
        }
        return new() { Repositories = r, Actors = actors };
    }
}
