using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Entities.Audit;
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
public sealed class RepositoryAccessTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task User_and_group_bindings_grant_and_revoke_repository_access_at_once()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var repository = await CatalogTestData.AddRepositoryAsync(fixture);
        var get = new GetRepositoryAccessRequest { RepositoryId = repository };
        await AssertDeniedAsync(() => gateway.InvokeAsync(get, Other(fixture), Ct));

        var revision = await ChangeAsync(gateway, fixture, repository, 1, add: [User(fixture.OtherActor, AccessRepositoryRole.Maintainer)]);
        var read = await gateway.InvokeAsync(get, Other(fixture), Ct);
        Assert.Equal(revision, read.AccessRevision);
        var binding = Assert.Single(read.Bindings);
        Assert.Equal((RepositoryBindingSubjectKind.User, fixture.OtherActor, AccessRepositoryRole.Maintainer),
            (binding.Subject.Kind, binding.Subject.Id, binding.Role));
        // A Maintainer reads bindings but cannot change them.
        await AssertDeniedAsync(() => gateway.InvokeAsync(new ChangeRepositoryAccessRequest { RepositoryId = repository, ExpectedAccessRevision = revision,
            Add = [User(fixture.OtherActor, AccessRepositoryRole.Admin)] }, Other(fixture), Ct));

        revision = await ChangeAsync(gateway, fixture, repository, revision, remove: [User(fixture.OtherActor, AccessRepositoryRole.Maintainer)]);
        await AssertDeniedAsync(() => gateway.InvokeAsync(get, Other(fixture), Ct));

        var group = await gateway.InvokeAsync(new CreateGroupRequest { Name = "Maintainers" }, Trusted(fixture.Authority), Ct);
        var joined = await gateway.InvokeAsync(new ChangeGroupMembersRequest { GroupId = group.GroupId, Add = [fixture.OtherActor, fixture.Actor],
            ExpectedRevision = group.Revision }, Trusted(fixture.Authority), Ct);
        revision = await ChangeAsync(gateway, fixture, repository, joined.AccessRevision,
            add: [new() { Kind = RepositoryBindingSubjectKind.Group, Id = group.GroupId, Role = AccessRepositoryRole.Maintainer }]);
        var groupBinding = Assert.Single((await gateway.InvokeAsync(get, Other(fixture), Ct)).Bindings);
        Assert.Equal((RepositoryBindingSubjectKind.Group, group.GroupId, "Maintainers"), (groupBinding.Subject.Kind, groupBinding.Subject.Id, groupBinding.Subject.Name));
        // The group's binding is part of the group: its revision advances and the group page lists it.
        var detail = await gateway.InvokeAsync(new GetGroupRequest { GroupId = group.GroupId }, Trusted(fixture.Authority), Ct);
        Assert.Equal(group.Revision + 2, detail.Group.Revision);
        Assert.Equal(repository, Assert.Single(detail.RepositoryBindings).RepositoryId);

        // The member change is one change set with a row per added member, each referencing its member.
        await using var db = fixture.TenantDb();
        var added = await db.AuditEvents.Where(x => x.Action == AuditActions.GroupMemberAdded.Name).ToListAsync(Ct);
        Assert.Equal(2, added.Count);
        Assert.Single(added.Select(x => x.ChangeSetId).Distinct());
        Assert.All(added, x => Assert.Equal((AuditObjectKind.Group, group.GroupId.ToString("D"), "Maintainers"), (x.SubjectKind, x.SubjectKey, x.SubjectLabel)));
        var ids = added.Select(x => x.AuditEventId).ToArray();
        Assert.Equal(new[] { fixture.Actor, fixture.OtherActor }.Select(x => x.ToString("D")).Order(), (await db.AuditEventReferences
            .Where(x => ids.Contains(x.AuditEventId) && x.Role == AuditReferenceRole.Member).Select(x => x.Key).ToListAsync(Ct)).Order());
    }

    [Fact]
    public async Task Changes_name_user_members_and_live_groups_against_the_current_revision()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var repository = await CatalogTestData.AddRepositoryAsync(fixture);
        var robot = (await gateway.InvokeAsync(new CreateServiceAccountRequest { Name = "Robot", TenantRoles = [], RepositoryReaderIds = [] },
            Trusted(fixture.Authority), Ct)).ServiceAccount.ActorId;
        var revision = (await gateway.InvokeAsync(new GetRepositoryAccessRequest { RepositoryId = repository }, Trusted(fixture.Authority), Ct)).AccessRevision;
        async Task<FailureCode> FailsAsync(RepositoryBindingChange change, long expected) =>
            (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new ChangeRepositoryAccessRequest
                { RepositoryId = repository, ExpectedAccessRevision = expected, Add = [change] }, Trusted(fixture.Authority), Ct).AsTask())).Code;
        Assert.Equal(FailureCode.InvalidArgument, await FailsAsync(User(robot, AccessRepositoryRole.Reader), revision));
        Assert.Equal(FailureCode.InvalidArgument, await FailsAsync(User(Guid.NewGuid(), AccessRepositoryRole.Reader), revision));
        Assert.Equal(FailureCode.NotFound, await FailsAsync(new() { Kind = RepositoryBindingSubjectKind.Group, Id = Guid.NewGuid(), Role = AccessRepositoryRole.Reader }, revision));
        Assert.Equal(FailureCode.RevisionChanged, await FailsAsync(User(fixture.OtherActor, AccessRepositoryRole.Reader), revision - 1));
        // Adding an existing binding changes nothing and keeps the revision.
        revision = await ChangeAsync(gateway, fixture, repository, revision, add: [User(fixture.OtherActor, AccessRepositoryRole.Reader)]);
        Assert.Equal(revision, await ChangeAsync(gateway, fixture, repository, revision, add: [User(fixture.OtherActor, AccessRepositoryRole.Reader)]));
    }

    [Fact]
    public async Task Base_role_reads_every_repository_for_human_members_and_requires_an_administrator()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var repository = await CatalogTestData.AddRepositoryAsync(fixture);
        var read = new GetRepositoryRequest { RepositoryId = repository };
        await AssertDeniedAsync(() => gateway.InvokeAsync(read, Other(fixture), Ct));
        Assert.Equal(RepositoryPermissions.None, (await gateway.InvokeAsync(new GetTenantAccessRequest(), Other(fixture), Ct)).RepositoryPermissions);
        var revision = (await gateway.InvokeAsync(new GetTenantAccessRequest(), Trusted(fixture.Authority), Ct)).Access.TenantAccessRevision;
        await AssertDeniedAsync(() => gateway.InvokeAsync(new SetBaseRepositoryRoleRequest { Role = AccessBaseRepositoryRole.Reader,
            ExpectedAccessRevision = revision }, Other(fixture), Ct));
        var set = await gateway.InvokeAsync(new SetBaseRepositoryRoleRequest { Role = AccessBaseRepositoryRole.Reader, ExpectedAccessRevision = revision },
            Trusted(fixture.Authority), Ct);
        Assert.Equal(revision + 1, set.AccessRevision);
        var member = await gateway.InvokeAsync(new GetTenantAccessRequest(), Other(fixture), Ct);
        Assert.Equal(AccessBaseRepositoryRole.Reader, member.BaseRepositoryRole);
        Assert.True(member.RepositoryPermissions.HasFlag(RepositoryPermissions.MetadataRead | RepositoryPermissions.CodeRead));
        Assert.Equal(repository, (await gateway.InvokeAsync(read, Other(fixture), Ct)).RepositoryId);
        await gateway.InvokeAsync(new SetBaseRepositoryRoleRequest { Role = AccessBaseRepositoryRole.None, ExpectedAccessRevision = set.AccessRevision },
            Trusted(fixture.Authority), Ct);
        await AssertDeniedAsync(() => gateway.InvokeAsync(read, Other(fixture), Ct));
    }

    [Fact]
    public async Task Explanation_lists_every_source_of_a_members_access()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var repository = await CatalogTestData.AddRepositoryAsync(fixture);
        var group = await gateway.InvokeAsync(new CreateGroupRequest { Name = "Readers" }, Trusted(fixture.Authority), Ct);
        var changed = await gateway.InvokeAsync(new ChangeGroupMembersRequest { GroupId = group.GroupId, Add = [fixture.OtherActor], ExpectedRevision = group.Revision },
            Trusted(fixture.Authority), Ct);
        var roles = await gateway.InvokeAsync(new SetGroupRolesRequest { GroupId = group.GroupId, Roles = [AccessTenantRole.RepositoryReader],
            ExpectedRevision = changed.Revision }, Trusted(fixture.Authority), Ct);
        var revision = await ChangeAsync(gateway, fixture, repository, roles.AccessRevision, add:
        [
            User(fixture.OtherActor, AccessRepositoryRole.Triage),
            new() { Kind = RepositoryBindingSubjectKind.Group, Id = group.GroupId, Role = AccessRepositoryRole.SecurityReader }
        ]);
        revision = (await gateway.InvokeAsync(new SetBaseRepositoryRoleRequest { Role = AccessBaseRepositoryRole.Reader, ExpectedAccessRevision = revision },
            Trusted(fixture.Authority), Ct)).AccessRevision;
        var explained = await gateway.InvokeAsync(new ExplainRepositoryAccessRequest { RepositoryId = repository, ActorId = fixture.OtherActor },
            Trusted(fixture.Authority), Ct);
        Assert.Equal([MemberStatus.Active], explained.Status);
        Assert.Equal(revision, explained.AccessRevision);
        Assert.Equal(
        [
            (RepositoryAccessSourceKind.BaseRole, (AccessRepositoryRole?)AccessRepositoryRole.Reader, (AccessTenantRole?)null, (Guid?)null),
            (RepositoryAccessSourceKind.Direct, AccessRepositoryRole.Triage, null, null),
            (RepositoryAccessSourceKind.Group, AccessRepositoryRole.SecurityReader, null, group.GroupId),
            (RepositoryAccessSourceKind.GroupTenantRole, null, AccessTenantRole.RepositoryReader, group.GroupId)
        ], explained.Sources.Select(x => (x.Kind, x.RepositoryRole, x.TenantRole, x.Group?.Id)));
        var administrator = await gateway.InvokeAsync(new ExplainRepositoryAccessRequest { RepositoryId = repository, ActorId = fixture.Actor },
            Trusted(fixture.Authority), Ct);
        Assert.Equal([RepositoryAccessSourceKind.Administrator, RepositoryAccessSourceKind.BaseRole], administrator.Sources.Select(x => x.Kind));
        var access = await gateway.InvokeAsync(new GetRepositoryAccessRequest { RepositoryId = repository }, Trusted(fixture.Authority), Ct);
        Assert.Equal((2, 1, AccessBaseRepositoryRole.Reader), (access.BindingCount, access.AdministratorCount, access.BaseRole));
        var role = Assert.Single(access.TenantRoleBindings);
        Assert.Equal((group.GroupId, AccessTenantRole.RepositoryReader), (role.Subject.Id, role.Role));

        // A member the managing directory deactivated keeps the sources, none of them in effect.
        await using (var db = fixture.SystemDb())
        {
            var connection = fixture.AddConnection(db, fixture.Tenant, "https://directory.example.test", allowed: true, name: "Okta");
            var directory = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            db.ScimDirectories.Add(new()
            {
                TenantId = fixture.Tenant, DirectoryId = directory, ConnectionId = connection, Preset = SignInTemplate.Okta, State = ScimDirectoryState.Syncing,
                Issuer = "https://directory.example.test", SubjectMapping = SignInSubjectMapping.Subject, CreatedAt = now, CreatedByActorId = fixture.Actor,
                ProvenAt = now, ProvenByActorId = fixture.Actor, ProvenIdentityRevision = 1, ProvenUserId = Guid.NewGuid()
            });
            db.ScimDirectoryUsers.Add(new()
            {
                TenantId = fixture.Tenant, DirectoryId = directory, UserId = Guid.CreateVersion7(), UserName = "other", UserNameKey = "other", ExternalId = "other",
                Subject = "other", Active = false, ActorId = fixture.OtherActor, CreatedAt = now, UpdatedAt = now
            });
            (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.OtherActor, Ct)).SourceDirectoryId = directory;
            await db.SaveChangesAsync(Ct);
        }
        var deactivated = await gateway.InvokeAsync(new ExplainRepositoryAccessRequest { RepositoryId = repository, ActorId = fixture.OtherActor },
            Trusted(fixture.Authority), Ct);
        Assert.Equal([MemberStatus.DirectoryDeactivated], deactivated.Status);
        Assert.Equal(4, deactivated.Sources.Count);
    }

    private static RepositoryBindingChange User(Guid actor, AccessRepositoryRole role) => new() { Kind = RepositoryBindingSubjectKind.User, Id = actor, Role = role };

    private static async Task<long> ChangeAsync(OperationInvoker gateway, IdentityFixture fixture, long repository, long revision,
        RepositoryBindingChange[]? add = null, RepositoryBindingChange[]? remove = null) =>
        (await gateway.InvokeAsync(new ChangeRepositoryAccessRequest { RepositoryId = repository, ExpectedAccessRevision = revision, Add = add ?? [], Remove = remove ?? [] },
            Trusted(fixture.Authority), Ct)).AccessRevision;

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
