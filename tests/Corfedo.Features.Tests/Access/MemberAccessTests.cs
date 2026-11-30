using System.Text.Json;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Identity;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Catalog;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Features.Tests.Access;

[Trait("Category", "Integration")]
public sealed class MemberAccessTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Member_search_matches_name_or_working_email_and_combines_filters()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using (var db = fixture.SystemDb())
        {
            var members = await db.Memberships.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant).ToListAsync(Ct);
            members.Single(x => x.ActorId == fixture.Actor).DisplayName = "Ana Admin";
            members.Single(x => x.ActorId == fixture.OtherActor).DisplayName = "Bo";
            db.ExternalIdentities.AddRange(
                new ExternalIdentity { Issuer = IdentityFixture.Issuer, Subject = "bo", ActorId = fixture.OtherActor, Email = "bo.builder@example.test" },
                // An identity under an issuer this workspace does not use is never searched.
                new ExternalIdentity { Issuer = "https://elsewhere.example.test", Subject = "ana", ActorId = fixture.Actor, Email = "ana.builder@example.test" });
            db.GroupMembers.Add(new() { TenantId = fixture.Tenant, GroupId = fixture.Group, ActorId = fixture.OtherActor });
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        async Task<Guid[]> ListAsync(ListMembersRequest request) =>
            (await gateway.InvokeAsync(request, Trusted(fixture.Authority), Ct)).Members.Select(x => x.ActorId).ToArray();

        Assert.Equal([fixture.OtherActor], await ListAsync(new() { Query = "BUILDER" }));
        Assert.Equal([fixture.Actor], await ListAsync(new() { Query = "ana" }));
        Assert.Equal([fixture.Actor], await ListAsync(new() { Role = AccessMemberRole.Administrator }));
        // Both members are in the group; the role filter narrows it.
        Assert.Equal(new[] { fixture.OtherActor, fixture.Actor }.Order(), (await ListAsync(new() { GroupId = fixture.Group, Kind = AccessMemberKind.User })).Order());
        Assert.Equal([fixture.OtherActor], await ListAsync(new() { GroupId = fixture.Group, Role = AccessMemberRole.Member }));
        Assert.Empty(await ListAsync(new() { GroupId = fixture.Group, Status = MemberStatus.Suspended }));
        Assert.Empty(await ListAsync(new() { Kind = AccessMemberKind.ServiceAccount }));
        // Wildcards in the query match themselves.
        Assert.Empty(await ListAsync(new() { Query = "%" }));
    }

    [Fact]
    public async Task Status_filter_pages_with_its_cursor_and_applies_to_removed_members()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        Guid sam = Guid.NewGuid(), sue = Guid.NewGuid(), rob = Guid.NewGuid(), dee = Guid.NewGuid();
        await using (var db = fixture.SystemDb())
        {
            db.Actors.AddRange(new Actor { ActorId = sam }, new Actor { ActorId = sue }, new Actor { ActorId = rob }, new Actor { ActorId = dee, State = ActorState.Disabled });
            var removedAt = DateTimeOffset.UtcNow;
            db.Memberships.AddRange(
                new TenantMembership { TenantId = fixture.Tenant, ActorId = sam, DisplayName = "Sam", State = MembershipState.Suspended },
                new TenantMembership { TenantId = fixture.Tenant, ActorId = sue, DisplayName = "Sue", State = MembershipState.Suspended },
                // Removed members are suspended; Dee's account is disabled as well.
                new TenantMembership { TenantId = fixture.Tenant, ActorId = rob, DisplayName = "Rob", State = MembershipState.Suspended, RemovedAt = removedAt },
                new TenantMembership { TenantId = fixture.Tenant, ActorId = dee, DisplayName = "Dee", State = MembershipState.Suspended, RemovedAt = removedAt });
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        Task<ListMembersResponse> ListAsync(ListMembersRequest request) => gateway.InvokeAsync(request, Trusted(fixture.Authority), Ct).AsTask();

        var first = await ListAsync(new() { Status = MemberStatus.Suspended, Limit = 1 });
        Assert.Equal([sam], first.Members.Select(x => x.ActorId));
        var second = await ListAsync(new() { Status = MemberStatus.Suspended, Limit = 1, Cursor = first.NextCursor });
        Assert.Equal([sue], second.Members.Select(x => x.ActorId));
        Assert.Null(second.NextCursor);
        // The cursor belongs to the filter it was read with.
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() =>
            ListAsync(new() { Status = MemberStatus.Active, Limit = 1, Cursor = first.NextCursor }))).Code);

        var removed = await ListAsync(new() { Removed = true, Status = MemberStatus.Suspended });
        Assert.Equal([(dee, new[] { MemberStatus.Suspended, MemberStatus.AccountDisabled }), (rob, new[] { MemberStatus.Suspended })],
            removed.Members.Select(x => (x.ActorId, x.Status.ToArray())));
        Assert.Equal([dee], (await ListAsync(new() { Removed = true, Status = MemberStatus.AccountDisabled })).Members.Select(x => x.ActorId));
        Assert.Empty((await ListAsync(new() { Removed = true, Status = MemberStatus.Active })).Members);
        Assert.Equal(new[] { fixture.Actor, fixture.OtherActor }.Order(),
            (await ListAsync(new() { Status = MemberStatus.Active })).Members.Select(x => x.ActorId).Order());
    }

    [Fact]
    public async Task Member_detail_and_repository_access_name_every_source_and_count_repositories_the_caller_cannot_administer()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var shown = await CatalogTestData.AddRepositoryAsync(fixture, external: "1");
        var other = await CatalogTestData.AddRepositoryAsync(fixture, external: "2");
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var group = await gateway.InvokeAsync(new CreateGroupRequest { Name = "Engineering", Description = "Builds the product" }, Trusted(fixture.Authority), Ct);
        var joined = await gateway.InvokeAsync(new ChangeGroupMembersRequest { GroupId = group.GroupId, Add = [fixture.OtherActor], ExpectedRevision = group.Revision },
            Trusted(fixture.Authority), Ct);
        var roles = await gateway.InvokeAsync(new SetGroupRolesRequest { GroupId = group.GroupId, Roles = [AccessTenantRole.AuditReader, AccessTenantRole.RepositoryReader],
            ExpectedRevision = joined.Revision }, Trusted(fixture.Authority), Ct);
        var changed = await gateway.InvokeAsync(new ChangeGroupRepositoriesRequest { GroupId = group.GroupId, ExpectedAccessRevision = roles.AccessRevision,
            Add = [new() { RepositoryId = shown, Role = AccessRepositoryRole.Maintainer }, new() { RepositoryId = other, Role = AccessRepositoryRole.Triage }] },
            Trusted(fixture.Authority), Ct);
        var direct = await gateway.InvokeAsync(new ChangeRepositoryAccessRequest { RepositoryId = shown, ExpectedAccessRevision = changed.AccessRevision,
            Add = [new() { Kind = RepositoryBindingSubjectKind.User, Id = fixture.OtherActor, Role = AccessRepositoryRole.Reader }] }, Trusted(fixture.Authority), Ct);

        var detail = await gateway.InvokeAsync(new GetMemberRequest { ActorId = fixture.OtherActor }, Trusted(fixture.Authority), Ct);
        Assert.Equal(direct.AccessRevision, detail.AccessRevision);
        Assert.Equal([(AccessTenantRole.RepositoryReader, group.GroupId), (AccessTenantRole.AuditReader, group.GroupId)],
            detail.TenantRoles.Select(x => (x.Role, x.Group!.GroupId)));

        var access = await gateway.InvokeAsync(new ListMemberRepositoryAccessRequest { ActorId = fixture.OtherActor, Limit = 1 }, Trusted(fixture.Authority), Ct);
        Assert.Equal([MemberStatus.Active], access.Status);
        var everywhere = Assert.Single(access.Everywhere);
        Assert.Equal((RepositoryAccessSourceKind.GroupTenantRole, AccessTenantRole.RepositoryReader, group.GroupId),
            (everywhere.Kind, everywhere.TenantRole, everywhere.Group!.Id));
        var first = Assert.Single(access.Repositories);
        Assert.Equal(0, access.HiddenRepositoryCount);
        var next = await gateway.InvokeAsync(new ListMemberRepositoryAccessRequest { ActorId = fixture.OtherActor, Cursor = access.NextCursor, Limit = 1 },
            Trusted(fixture.Authority), Ct);
        Assert.Null(next.NextCursor);
        var listed = new[] { first, Assert.Single(next.Repositories) }.ToDictionary(x => x.RepositoryId);
        Assert.Equal([(RepositoryAccessSourceKind.Direct, AccessRepositoryRole.Reader), (RepositoryAccessSourceKind.Group, AccessRepositoryRole.Maintainer)],
            listed[shown].Sources.Select(x => (x.Kind, x.RepositoryRole!.Value)));
        Assert.Equal([(RepositoryAccessSourceKind.Group, AccessRepositoryRole.Triage)], listed[other].Sources.Select(x => (x.Kind, x.RepositoryRole!.Value)));

        // As an access manager the member lists only repositories it administers: Maintainer on one, Triage on the other.
        await using (var db = fixture.TenantDb())
        {
            db.GroupGrants.Add(new() { TenantId = fixture.Tenant, GroupId = group.GroupId, Role = TenantRole.AccessManager });
            await db.SaveChangesAsync(Ct);
        }
        var own = await gateway.InvokeAsync(new ListMemberRepositoryAccessRequest { ActorId = fixture.OtherActor }, Other(fixture), Ct);
        Assert.Equal((shown, 1), (Assert.Single(own.Repositories).RepositoryId, own.HiddenRepositoryCount));
    }

    [Fact]
    public async Task Group_repository_changes_apply_together_or_not_at_all()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var first = await CatalogTestData.AddRepositoryAsync(fixture, external: "1");
        var second = await CatalogTestData.AddRepositoryAsync(fixture, external: "2");
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var group = await gateway.InvokeAsync(new CreateGroupRequest { Name = "Reviewers" }, Trusted(fixture.Authority), Ct);
        var revision = (await gateway.InvokeAsync(new GetGroupRequest { GroupId = group.GroupId }, Trusted(fixture.Authority), Ct)).AccessRevision;

        var missing = await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new ChangeGroupRepositoriesRequest { GroupId = group.GroupId,
            ExpectedAccessRevision = revision, Add = [new() { RepositoryId = first, Role = AccessRepositoryRole.Reader },
                new() { RepositoryId = 999_999, Role = AccessRepositoryRole.Reader }] }, Trusted(fixture.Authority), Ct).AsTask());
        Assert.Equal(FailureCode.NotFound, missing.Code);
        Assert.Empty((await gateway.InvokeAsync(new GetGroupRequest { GroupId = group.GroupId }, Trusted(fixture.Authority), Ct)).RepositoryBindings);

        var added = await gateway.InvokeAsync(new ChangeGroupRepositoriesRequest { GroupId = group.GroupId, ExpectedAccessRevision = revision,
            Add = [new() { RepositoryId = first, Role = AccessRepositoryRole.Reader }, new() { RepositoryId = second, Role = AccessRepositoryRole.Reader }] },
            Trusted(fixture.Authority), Ct);
        Assert.Equal(revision + 1, added.AccessRevision);
        var stale = await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new ChangeGroupRepositoriesRequest { GroupId = group.GroupId,
            ExpectedAccessRevision = revision, Remove = [new() { RepositoryId = first, Role = AccessRepositoryRole.Reader }] }, Trusted(fixture.Authority), Ct).AsTask());
        Assert.Equal(FailureCode.RevisionChanged, stale.Code);

        // A role change is a removal and an addition in one request.
        var changed = await gateway.InvokeAsync(new ChangeGroupRepositoriesRequest { GroupId = group.GroupId, ExpectedAccessRevision = added.AccessRevision,
            Remove = [new() { RepositoryId = first, Role = AccessRepositoryRole.Reader }], Add = [new() { RepositoryId = first, Role = AccessRepositoryRole.Maintainer }] },
            Trusted(fixture.Authority), Ct);
        var detail = await gateway.InvokeAsync(new GetGroupRequest { GroupId = group.GroupId }, Trusted(fixture.Authority), Ct);
        Assert.Equal(changed.AccessRevision, detail.AccessRevision);
        Assert.Equal(new[] { (first, AccessRepositoryRole.Maintainer), (second, AccessRepositoryRole.Reader) }.Order(),
            detail.RepositoryBindings.Select(x => (x.RepositoryId, x.Role)).Order());
        Assert.Equal(2, detail.Group.RepositoryCount);

        // A caller without repository administration changes nothing.
        await AssertDeniedAsync(() => gateway.InvokeAsync(new ChangeGroupRepositoriesRequest { GroupId = group.GroupId, ExpectedAccessRevision = changed.AccessRevision,
            Remove = [new() { RepositoryId = second, Role = AccessRepositoryRole.Reader }] }, Other(fixture), Ct));
    }

    [Fact]
    public async Task Group_description_is_set_and_changed_with_the_name_and_audited_without_its_text()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var created = await gateway.InvokeAsync(new CreateGroupRequest { Name = "Security", Description = "Reviews findings" }, Trusted(fixture.Authority), Ct);
        var invalid = await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new ChangeGroupRequest { GroupId = created.GroupId, Name = "Security",
            Description = " padded ", ExpectedRevision = created.Revision }, Trusted(fixture.Authority), Ct).AsTask());
        Assert.Equal(FailureCode.InvalidArgument, invalid.Code);

        var unchanged = await gateway.InvokeAsync(new ChangeGroupRequest { GroupId = created.GroupId, Name = "Security", Description = "Reviews findings",
            ExpectedRevision = created.Revision }, Trusted(fixture.Authority), Ct);
        Assert.Equal((created.Revision, created.AccessRevision), (unchanged.Revision, unchanged.AccessRevision));
        var changed = await gateway.InvokeAsync(new ChangeGroupRequest { GroupId = created.GroupId, Name = "Security", Description = null,
            ExpectedRevision = created.Revision }, Trusted(fixture.Authority), Ct);
        var listed = Assert.Single((await gateway.InvokeAsync(new ListGroupsRequest { Query = "secur" }, Trusted(fixture.Authority), Ct)).Groups);
        Assert.Equal((changed.Revision, (string?)null), (listed.Revision, listed.Description));

        await using var db = fixture.TenantDb();
        var audit = await db.AuditEvents.SingleAsync(x => x.Action == AuditActions.GroupChanged.Name, Ct);
        Assert.True(JsonDocument.Parse(audit.Detail!).RootElement.GetProperty("descriptionChanged").GetBoolean());
        Assert.DoesNotContain("Reviews findings", audit.Detail!);
    }

    private static async Task AssertDeniedAsync<T>(Func<ValueTask<T>> call) =>
        Assert.Contains((await Assert.ThrowsAsync<OperationFailure>(() => call().AsTask())).Code, new[] { FailureCode.PermissionDenied, FailureCode.NotFound });

    private static TrustedInvocation Other(IdentityFixture fixture) =>
        Trusted(fixture.Authority with { ActorId = fixture.OtherActor, ContinuityId = Guid.NewGuid() });

    private static TrustedInvocation Trusted(InvocationAuthority caller) => new(AccessTransport.TestSender(), caller);

    private static async Task<IHost> StartAsync(IdentityFixture fixture)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway);
        await host.StartAsync(Ct);
        return host;
    }
}
