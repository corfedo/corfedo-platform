using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Access.WorkspaceDirectory;

[Trait("Category", "Integration")]
public sealed class DirectorySearchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Search_matches_names_case_insensitively_within_kinds_and_excludes_inactive_system_deleted_and_foreign_entries()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var world = await SeedAsync(fixture);
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = transport.Local;
        async Task<DirectoryEntry[]> Search(string query, DirectoryKinds kinds = DirectoryKinds.All) =>
            (await gateway.InvokeAsync(new SearchDirectoryRequest { Query = query, Kinds = kinds }, fixture.Authority, Ct)).Entries.ToArray();

        Assert.Equal([(DirectoryEntryKind.User, world.Builder, "Bob_Builder"), (DirectoryEntryKind.ServiceAccount, world.Robot, "Build robot"),
            (DirectoryEntryKind.Group, world.Builders, "Builders")], (await Search(" BU ")).Select(x => (x.Kind, x.Id, x.Name)));
        Assert.Equal([world.Builder], (await Search("bob")).Select(x => x.Id));
        Assert.Equal([world.Builder], (await Search("_")).Select(x => x.Id));
        Assert.Empty(await Search("%"));
        Assert.Equal([world.Builders], (await Search("bu", DirectoryKinds.Groups)).Select(x => x.Id));
        Assert.Equal([world.Builder, world.Builders], (await Search("bu", DirectoryKinds.Users | DirectoryKinds.Groups)).Select(x => x.Id));
        Assert.Empty(await Search("elsewhere"));
    }

    [Fact]
    public async Task Pages_follow_name_order_with_unnamed_members_last_and_cursors_bind_their_query_and_kinds()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var world = await SeedAsync(fixture);
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var entries = new List<DirectoryEntry>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = await transport.Local.InvokeAsync(new SearchDirectoryRequest { Limit = 2, Cursor = cursor }, fixture.Authority, Ct);
            entries.AddRange(page.Entries);
            cursor = page.NextCursor;
            Assert.True(++pages <= 4);
        } while (cursor is not null);
        Assert.Equal([fixture.Actor, world.Builder, world.Robot, world.Builders, fixture.Group], entries.Take(5).Select(x => x.Id));
        Assert.Equal(new[] { fixture.OtherActor, world.Unnamed }.Order(), entries.Skip(5).Select(x => x.Id).Order());
        Assert.All(entries.Skip(5), x => Assert.Null(x.Name));

        var first = await transport.Local.InvokeAsync(new SearchDirectoryRequest { Limit = 1 }, fixture.Authority, Ct);
        foreach (var misuse in new[] { new SearchDirectoryRequest { Query = "b", Cursor = first.NextCursor },
                     new SearchDirectoryRequest { Kinds = DirectoryKinds.Groups, Cursor = first.NextCursor }, new SearchDirectoryRequest { Cursor = "bm90IGEgY3Vyc29y" } })
            Assert.Equal(FailureCode.InvalidArgument,
                (await Assert.ThrowsAsync<OperationFailure>(async () => await transport.Local.InvokeAsync(misuse, fixture.Authority, Ct))).Code);
    }

    [Fact]
    public async Task Administrators_and_administrative_roles_may_search_plain_members_may_not_and_invalid_requests_are_rejected()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await SeedAsync(fixture);
        var roles = new[] { TenantRole.AccessManager, TenantRole.AiAdministrator, TenantRole.AuditReader }.ToDictionary(x => x, _ => Guid.NewGuid());
        await using (var db = fixture.SystemDb())
        {
            (await db.Tenants.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant, Ct)).BaseRepositoryRole = BaseRepositoryRole.Reader;
            foreach (var (role, actor) in roles)
            {
                db.Actors.Add(new Actor { ActorId = actor });
                db.Memberships.Add(new TenantMembership { TenantId = fixture.Tenant, ActorId = actor });
                db.ActorGrants.Add(new() { TenantId = fixture.Tenant, ActorId = actor, Role = role });
            }
            await db.SaveChangesAsync(Ct);
        }
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var search = new SearchDirectoryRequest { Query = "bu" };
        InvocationAuthority As(Guid actor) => fixture.Authority with { ActorId = actor, ContinuityId = Guid.NewGuid() };

        // A plain member who reads every repository through the base role still cannot list the workspace's members and groups.
        Assert.Equal(FailureCode.PermissionDenied,
            (await Assert.ThrowsAsync<OperationFailure>(async () => await transport.Local.InvokeAsync(search, As(fixture.OtherActor), Ct))).Code);
        Assert.NotEmpty((await transport.Local.InvokeAsync(search, fixture.Authority, Ct)).Entries);
        foreach (var actor in roles.Values)
            Assert.NotEmpty((await transport.Local.InvokeAsync(search, As(actor), Ct)).Entries);
        foreach (var invalid in new[] { new SearchDirectoryRequest { Kinds = DirectoryKinds.None }, new SearchDirectoryRequest { Kinds = (DirectoryKinds)8 },
                     new SearchDirectoryRequest { Limit = 101 }, new SearchDirectoryRequest { Query = new string('a', 101) },
                     new SearchDirectoryRequest { Query = "a\nb" }, new SearchDirectoryRequest { Cursor = "" } })
            Assert.Equal(FailureCode.InvalidArgument,
                (await Assert.ThrowsAsync<OperationFailure>(async () => await transport.Local.InvokeAsync(invalid, fixture.Authority, Ct))).Code);
    }

    [Fact]
    public async Task Repository_administrators_find_users_and_groups_to_add_on_their_repository_only()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var world = await SeedAsync(fixture);
        var (administered, other) = (await CatalogTestData.AddRepositoryAsync(fixture), await CatalogTestData.AddRepositoryAsync(fixture, external: "43"));
        await using (var db = fixture.SystemDb())
        {
            (await db.Tenants.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant, Ct)).BaseRepositoryRole = BaseRepositoryRole.Reader;
            db.RepositoryActorGrants.Add(new() { TenantId = fixture.Tenant, RepositoryId = administered, ActorId = world.Builder, Role = RepositoryRole.Admin });
            await db.SaveChangesAsync(Ct);
        }
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var gateway = transport.Local;
        var administrator = fixture.Authority with { ActorId = world.Builder, ContinuityId = Guid.NewGuid() };
        var reader = fixture.Authority with { ActorId = fixture.OtherActor, ContinuityId = Guid.NewGuid() };
        async Task<FailureCode> FailsAsync(SearchRepositoryCandidatesRequest request, InvocationAuthority caller) =>
            (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(request, caller, Ct))).Code;

        // Users and groups only, matched and ordered as the directory does.
        var found = await gateway.InvokeAsync(new SearchRepositoryCandidatesRequest { RepositoryId = administered, Query = " BU " }, administrator, Ct);
        Assert.Equal([(DirectoryEntryKind.User, world.Builder, "Bob_Builder"), (DirectoryEntryKind.Group, world.Builders, "Builders")],
            found.Entries.Select(x => (x.Kind, x.Id, x.Name)));

        // Pages cover what the directory lists for users and groups, in its order, and cursors stay with their own operation.
        var entries = new List<DirectoryEntry>();
        string? cursor = null;
        do
        {
            var page = await gateway.InvokeAsync(new SearchRepositoryCandidatesRequest { RepositoryId = administered, Limit = 2, Cursor = cursor }, administrator, Ct);
            entries.AddRange(page.Entries);
            cursor = page.NextCursor;
        } while (cursor is not null);
        var directory = await gateway.InvokeAsync(new SearchDirectoryRequest { Kinds = DirectoryKinds.Users | DirectoryKinds.Groups }, fixture.Authority, Ct);
        Assert.Equal(directory.Entries.Select(x => x.Id).Take(4), entries.Select(x => x.Id).Take(4));
        Assert.Equal(directory.Entries.Select(x => x.Id).Order(), entries.Select(x => x.Id).Order());
        var directoryCursor = (await gateway.InvokeAsync(new SearchDirectoryRequest { Kinds = DirectoryKinds.Users | DirectoryKinds.Groups, Limit = 1 },
            fixture.Authority, Ct)).NextCursor;
        Assert.Equal(FailureCode.InvalidArgument, await FailsAsync(new() { RepositoryId = administered, Cursor = directoryCursor }, administrator));

        // The repository administrator is a plain member elsewhere: no directory, no other repository. A reader cannot search.
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await gateway.InvokeAsync(new SearchDirectoryRequest(), administrator, Ct))).Code);
        Assert.Equal(FailureCode.PermissionDenied, await FailsAsync(new() { RepositoryId = other }, administrator));
        Assert.Equal(FailureCode.PermissionDenied, await FailsAsync(new() { RepositoryId = administered }, reader));
        Assert.NotEmpty((await gateway.InvokeAsync(new SearchRepositoryCandidatesRequest { RepositoryId = other }, fixture.Authority, Ct)).Entries);
    }

    [Fact]
    public async Task Repository_maintainers_may_not_search_candidates()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var world = await SeedAsync(fixture);
        var repository = await CatalogTestData.AddRepositoryAsync(fixture);
        await using (var db = fixture.SystemDb())
        {
            db.RepositoryActorGrants.Add(new() { TenantId = fixture.Tenant, RepositoryId = repository, ActorId = world.Builder, Role = RepositoryRole.Maintainer });
            await db.SaveChangesAsync(Ct);
        }
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        var maintainer = fixture.Authority with { ActorId = world.Builder, ContinuityId = Guid.NewGuid() };

        // Maintainer reads the repository's administration but does not change it.
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await transport.Local.InvokeAsync(new SearchRepositoryCandidatesRequest { RepositoryId = repository }, maintainer, Ct))).Code);
    }

    private sealed record World(Guid Builder, Guid Robot, Guid Builders, Guid Unnamed);

    // Named entries in order: "Alice Admin" (the caller), "Bob_Builder", "Build robot", "Builders", "Owners" (the fixture group).
    // The other fixture member and one more user are unnamed. Suspended, system, deleted and foreign entries never appear.
    private static async Task<World> SeedAsync(IdentityFixture fixture)
    {
        var world = new World(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (suspended, system, foreign) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using var db = fixture.SystemDb();
        (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.Actor, Ct)).DisplayName = "Alice Admin";
        (await db.Groups.IgnoreQueryFilters().SingleAsync(x => x.GroupId == fixture.Group, Ct)).Name = "Owners";
        db.Actors.AddRange(new Actor { ActorId = world.Builder }, new Actor { ActorId = world.Robot, Kind = ActorKind.ServiceAccount },
            new Actor { ActorId = world.Unnamed }, new Actor { ActorId = suspended }, new Actor { ActorId = system, Kind = ActorKind.System },
            new Actor { ActorId = foreign });
        db.Memberships.AddRange(new TenantMembership { TenantId = fixture.Tenant, ActorId = world.Builder, DisplayName = "Bob_Builder" },
            new TenantMembership { TenantId = fixture.Tenant, ActorId = world.Robot, DisplayName = "Build robot" },
            new TenantMembership { TenantId = fixture.Tenant, ActorId = world.Unnamed },
            new TenantMembership { TenantId = fixture.Tenant, ActorId = suspended, DisplayName = "Bobby Suspended", State = MembershipState.Suspended },
            new TenantMembership { TenantId = fixture.Tenant, ActorId = system, DisplayName = "System bob" },
            new TenantMembership { TenantId = fixture.OtherTenant, ActorId = foreign, DisplayName = "Bob elsewhere" });
        db.Groups.AddRange(new Group { GroupId = world.Builders, TenantId = fixture.Tenant, Name = "Builders" },
            new Group { GroupId = Guid.NewGuid(), TenantId = fixture.Tenant, Name = "Bob deleted", IsDeleted = true },
            new Group { GroupId = Guid.NewGuid(), TenantId = fixture.OtherTenant, Name = "Bob group elsewhere" });
        await db.SaveChangesAsync(Ct);
        return world;
    }
}
