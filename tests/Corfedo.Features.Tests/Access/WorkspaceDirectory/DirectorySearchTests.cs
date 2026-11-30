using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Identity;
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
    public async Task Every_active_member_may_search_and_invalid_requests_are_rejected()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await SeedAsync(fixture);
        await using (var db = fixture.TenantDb())
        {
            (await db.Memberships.SingleAsync(x => x.ActorId == fixture.Actor, Ct)).Role = MembershipRole.Member;
            await db.SaveChangesAsync(Ct);
        }
        await using var transport = await AccessTransport.StartAsync(fixture, TestOperations.Register);
        Assert.NotEmpty((await transport.Local.InvokeAsync(new SearchDirectoryRequest { Query = "bu" }, fixture.Authority, Ct)).Entries);
        foreach (var invalid in new[] { new SearchDirectoryRequest { Kinds = DirectoryKinds.None }, new SearchDirectoryRequest { Kinds = (DirectoryKinds)8 },
                     new SearchDirectoryRequest { Limit = 101 }, new SearchDirectoryRequest { Query = new string('a', 101) },
                     new SearchDirectoryRequest { Query = "a\nb" }, new SearchDirectoryRequest { Cursor = "" } })
            Assert.Equal(FailureCode.InvalidArgument,
                (await Assert.ThrowsAsync<OperationFailure>(async () => await transport.Local.InvokeAsync(invalid, fixture.Authority, Ct))).Code);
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
