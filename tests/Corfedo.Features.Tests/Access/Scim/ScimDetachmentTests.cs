using System.Text.Json;
using System.Text.Json.Nodes;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Access.Scim.Endpoint;
using Corfedo.Features.Access.Scim.Groups;
using Corfedo.Features.Access.Scim.Users;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Snapshots;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Corfedo.Features.Tests.Access.Scim.ScimCoverageTests;

namespace Corfedo.Features.Tests.Access.Scim;

/// <summary>
/// An administrator's detachment of a directory: the lists its confirmation shows, what it changes for each kind of member, its groups and
/// offers, its credentials, and the administrator safeguard, in a host composed of every role.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ScimDetachmentTests
{
    private const string Okta = "https://okta.example.test";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Detaching_passes_members_and_groups_to_administrators_and_keeps_the_directory_restrictions_as_local_suspensions()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var connection = await AddConnectionAsync(fixture, Okta, SignInTemplate.Okta);
        Guid kept = Guid.NewGuid(), manual = Guid.NewGuid();
        await using (var db = fixture.SystemDb())
        {
            // The administrator signs in outside the directory's population; Kim is covered and never provisioned.
            db.ExternalIdentities.Add(new() { ActorId = fixture.Actor, Issuer = IdentityFixture.Issuer, Subject = "admin", VerifiedAt = DateTimeOffset.UtcNow });
            db.Actors.Add(new Actor { ActorId = kept });
            db.ExternalIdentities.Add(new ExternalIdentity { ActorId = kept, Issuer = Okta, Subject = "00u9" });
            db.Memberships.Add(new TenantMembership { TenantId = fixture.Tenant, ActorId = kept, DisplayName = "Kim" });
            db.Groups.Add(new Group { GroupId = manual, TenantId = fixture.Tenant, Name = "Support", SourceKind = GroupSourceKind.Manual });
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var (directory, hash) = await SyncingAsync(gateway, fixture, connection, """{ "userName": "tester@acme.test", "externalId": "00u1" }""", "00u1");
        var tester = TesterActor(fixture, directory);
        var inactive = await CreateUserAsync(gateway, fixture, directory, hash, """{ "userName": "ivy@acme.test", "externalId": "00u2", "displayName": "Ivy" }""");
        var deleted = await CreateUserAsync(gateway, fixture, directory, hash, """{ "userName": "dan@acme.test", "externalId": "00u3", "displayName": "Dan" }""");
        var testerUser = await UserIdAsync(fixture, tester);
        Assert.Null((await gateway.InvokeSystemAsync(new CreateScimGroup
        {
            TenantId = fixture.Tenant, DirectoryId = directory, CredentialHash = hash, Origin = Origin(),
            Values = ScimGroupJson.Values(JsonNode.Parse($$"""{ "displayName": "Engineering", "externalId": "g1", "members": [{ "value": "{{testerUser}}" }, { "value": "{{inactive.User}}" }] }"""))
        }, Ct)).Problem);
        Assert.Null((await gateway.InvokeSystemAsync(new PatchScimUser
        {
            TenantId = fixture.Tenant, DirectoryId = directory, CredentialHash = hash, Origin = Origin(), UserId = inactive.User,
            Operations = ScimUserJson.Patch(JsonNode.Parse("""{ "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"], "Operations": [{ "op": "replace", "path": "active", "value": false }] }"""))
        }, Ct)).Problem);
        Assert.Null((await gateway.InvokeSystemAsync(new DeleteScimUser
            { TenantId = fixture.Tenant, DirectoryId = directory, CredentialHash = hash, Origin = Origin(), UserId = deleted.User }, Ct)).Problem);
        await gateway.InvokeAsync(new CreateScimGroupHandoverRequest { DirectoryId = directory, GroupId = manual }, Admin(fixture), Ct);
        var coverage = await gateway.InvokeAsync(new GetScimCoverageRequest { DirectoryId = directory }, Admin(fixture), Ct);
        await gateway.InvokeAsync(new SetScimDirectoryStateRequest
        {
            DirectoryId = directory, ExpectedRevision = await DirectoryRevisionAsync(fixture, directory), State = AccessScimState.Required,
            ExpectedAccessRevision = coverage.AccessRevision
        }, Admin(fixture), Ct);
        Assert.Equal(2L, await CredentialRevisionAsync(fixture, kept));
        Assert.Equal(AccessAdmission.DirectoryDeactivated, (await AdmitAsync(gateway, fixture, inactive.Actor)).Admission);

        // Member reads name the managing directory and why a directory keeps a member out.
        var ivy = (await gateway.InvokeAsync(new GetMemberRequest { ActorId = inactive.Actor }, Admin(fixture), Ct)).Member;
        Assert.Equal(((Guid?)directory, connection, "Okta"), (ivy.ManagingDirectory?.DirectoryId, ivy.ManagingDirectory?.ConnectionId, ivy.ManagingDirectory?.ConnectionName));
        Assert.Equal([MemberStatus.DirectoryDeactivated], ivy.Status);
        Assert.Equal([AccessGroupSource.Directory], ivy.Groups.Select(x => x.Source));
        var kim = (await gateway.InvokeAsync(new GetMemberRequest { ActorId = kept }, Admin(fixture), Ct)).Member;
        Assert.Null(kim.ManagingDirectory);
        Assert.Equal([MemberStatus.NotProvisioned], kim.Status);
        Assert.Equal([MemberStatus.Active], (await gateway.InvokeAsync(new GetMemberRequest { ActorId = tester }, Admin(fixture), Ct)).Member.Status);
        // The status filter, the repository access and the group's members read the same status.
        async Task<Guid[]> ListAsync(MemberStatus status) => (await gateway.InvokeAsync(new ListMembersRequest { Status = status }, Admin(fixture), Ct))
            .Members.Select(x => x.ActorId).Order().ToArray();
        Assert.Equal(new[] { fixture.Actor, fixture.OtherActor, tester }.Order(), await ListAsync(MemberStatus.Active));
        Assert.Equal([inactive.Actor], await ListAsync(MemberStatus.DirectoryDeactivated));
        Assert.Equal([kept], await ListAsync(MemberStatus.NotProvisioned));
        Assert.Empty(await ListAsync(MemberStatus.Suspended));
        Assert.Equal([MemberStatus.DirectoryDeactivated],
            (await gateway.InvokeAsync(new ListMemberRepositoryAccessRequest { ActorId = inactive.Actor }, Admin(fixture), Ct)).Status);
        var engineering = await GroupIdAsync(fixture, "Engineering");
        async Task<(Guid, string)[]> GroupMembersAsync() => (await gateway.InvokeAsync(new ListGroupMembersRequest { GroupId = engineering }, Admin(fixture), Ct))
            .Members.Select(x => (x.ActorId, string.Join(", ", x.Status))).OrderBy(x => x.ActorId).ToArray();
        Assert.Equal(new[] { (tester, "Active"), (inactive.Actor, "DirectoryDeactivated") }.OrderBy(x => x.Item1), await GroupMembersAsync());

        var preview = await gateway.InvokeAsync(new GetScimDetachmentRequest { DirectoryId = directory }, Admin(fixture), Ct);
        Assert.Equal(2, preview.ManagedMembers);
        Assert.Equal([(inactive.Actor, "Ivy")], preview.Suspended.Select(x => (x.ActorId, x.DisplayName)));
        Assert.Equal([(kept, "Kim")], preview.Restored.Select(x => (x.ActorId, x.DisplayName)));
        Assert.Equal([deleted.Actor], preview.Removed.Select(x => x.ActorId));
        Assert.Equal(["Engineering"], preview.Groups.Select(x => x.Name));
        await using (var db = fixture.SystemDb())
        {
            var now = DateTimeOffset.UtcNow;
            db.ScimRequestProblems.Add(new()
            {
                TenantId = fixture.Tenant, DirectoryId = directory, ProblemId = Guid.NewGuid(), Cause = ScimProblemCause.UserNameTaken, ResourceKind = ScimResourceKind.User,
                SubjectKey = "dana@acme.test", SubjectName = "dana@acme.test", Count = 3, FirstAt = now, LastAt = now, Method = "POST", Path = "/scim/v2/x/Users",
                Status = 409, ScimType = "uniqueness", Detail = "Another user has this userName."
            });
            await db.SaveChangesAsync(Ct);
        }
        var detach = new DetachScimDirectoryRequest
            { DirectoryId = directory, ExpectedRevision = await DirectoryRevisionAsync(fixture, directory), ExpectedAccessRevision = preview.AccessRevision - 1 };
        // The confirmation holds only at the access revision the lists were read at.
        await AssertFailsAsync(FailureCode.RevisionChanged, () => gateway.InvokeAsync(detach, Admin(fixture), Ct));
        var detached = await gateway.InvokeAsync(detach with { ExpectedAccessRevision = preview.AccessRevision }, Admin(fixture), Ct);
        // Ivy's and Dan's suspensions, Kim's return and the group's source change each advance the access revision.
        Assert.Equal(preview.AccessRevision + 4, detached.AccessRevision);

        await using (var db = fixture.SystemDb())
        {
            var row = await db.ScimDirectories.IgnoreQueryFilters().SingleAsync(x => x.DirectoryId == directory, Ct);
            Assert.Equal(ScimDirectoryState.Detached, row.State);
            Assert.NotNull(row.DetachedAt);
            Assert.All(await db.ScimDirectoryCredentials.IgnoreQueryFilters().Where(x => x.DirectoryId == directory).ToListAsync(Ct), x => Assert.NotNull(x.RevokedAt));
            var members = await db.Memberships.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant).ToDictionaryAsync(x => x.ActorId, Ct);
            Assert.All(members.Values, x => Assert.Null(x.SourceDirectoryId));
            Assert.Equal((MembershipState.Active, (DateTimeOffset?)null), (members[tester].State, members[tester].RemovedAt));
            Assert.Equal((MembershipState.Suspended, (DateTimeOffset?)null), (members[inactive.Actor].State, members[inactive.Actor].RemovedAt));
            Assert.Equal(MembershipState.Suspended, members[deleted.Actor].State);
            Assert.NotNull(members[deleted.Actor].RemovedAt);
            Assert.Equal((MembershipState.Active, 3L), (members[kept].State, members[kept].CredentialRevision));
            var group = await db.Groups.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.Name == "Engineering", Ct);
            Assert.Equal((GroupSourceKind.Manual, (Guid?)null, (string?)null), (group.SourceKind, group.SourceDirectoryId, group.ExternalId));
            Assert.Equal(new[] { tester, inactive.Actor }.Order(),
                (await db.GroupMembers.IgnoreQueryFilters().Where(x => x.GroupId == group.GroupId).Select(x => x.ActorId).ToListAsync(Ct)).Order());
            Assert.False(await db.ScimGroupHandovers.IgnoreQueryFilters().AnyAsync(x => x.DirectoryId == directory, Ct));
            // Its problems go with it, names included.
            Assert.False(await db.ScimRequestProblems.IgnoreQueryFilters().AnyAsync(x => x.DirectoryId == directory, Ct));
            // Directory users and tombstones stay for audit, the live ones ended.
            Assert.Equal(3, await db.ScimDirectoryUsers.IgnoreQueryFilters().CountAsync(x => x.DirectoryId == directory, Ct));
            Assert.False(await db.ScimDirectoryUsers.IgnoreQueryFilters().AnyAsync(x => x.DirectoryId == directory && x.DeletedAt == null, Ct));

            var events = await db.AuditEvents.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant).ToListAsync(Ct);
            var entry = events.Single(x => x.Action == AuditActions.ScimDirectoryDetached.Name);
            Assert.Equal(new ScimDirectoryDetachedDetail { Managed = 2, Suspended = 1, Restored = 1, Removed = 1, Groups = 1, Credentials = 1 },
                JsonSerializer.Deserialize<ScimDirectoryDetachedDetail>(entry.Detail!, JsonSerializerOptions.Web));
            var suspensions = events.Where(x => x.Action == AuditActions.MembershipChanged.Name && x.CreatedAt >= entry.CreatedAt).ToList();
            Assert.Equal(2, suspensions.Count);
            Assert.All(suspensions, x => Assert.Contains("suspended", x.Detail));
            var references = await db.AuditEventReferences.IgnoreQueryFilters()
                .Where(x => x.Role == AuditReferenceRole.Directory && suspensions.Select(y => y.AuditEventId).Contains(x.AuditEventId)).CountAsync(Ct);
            Assert.Equal(2, references);
        }
        Assert.Equal(new[] { fixture.Actor, fixture.OtherActor, tester, kept }.Order(), await EffectiveMembersAsync(fixture));
        ivy = (await gateway.InvokeAsync(new GetMemberRequest { ActorId = inactive.Actor }, Admin(fixture), Ct)).Member;
        Assert.Null(ivy.ManagingDirectory);
        Assert.Equal([MemberStatus.Suspended], ivy.Status);
        Assert.Equal([inactive.Actor], await ListAsync(MemberStatus.Suspended));
        Assert.Empty(await ListAsync(MemberStatus.DirectoryDeactivated));
        Assert.Empty(await ListAsync(MemberStatus.NotProvisioned));
        Assert.Equal(new[] { (tester, "Active"), (inactive.Actor, "Suspended") }.OrderBy(x => x.Item1), await GroupMembersAsync());
        // A removed member's status has only the local and account conditions.
        Assert.Equal([MemberStatus.Suspended],
            (await gateway.InvokeAsync(new ListMembersRequest { Removed = true }, Admin(fixture), Ct)).Members.Single(x => x.ActorId == deleted.Actor).Status);
        Assert.Equal([AccessGroupSource.Manual], ivy.Groups.Select(x => x.Source));
        // The suspensions outlive the directory: a removed, suspended member waits for Allow to rejoin, and nobody is kept out by coverage.
        Assert.Equal(AccessAdmission.Suspended, (await AdmitAsync(gateway, fixture, deleted.Actor)).Admission);
        Assert.Equal(AccessAdmission.Suspended, (await AdmitAsync(gateway, fixture, inactive.Actor)).Admission);
        Assert.Equal(AccessAdmission.Member, (await AdmitAsync(gateway, fixture, kept)).Admission);

        // The directory's credential no longer works: a change is refused in PostgreSQL, and the endpoint refuses it once the change is announced.
        var refused = await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeSystemAsync(new CreateScimUser
        {
            TenantId = fixture.Tenant, DirectoryId = directory, CredentialHash = hash, Origin = Origin(),
            Values = ScimUserJson.Values(JsonNode.Parse("""{ "userName": "late@acme.test", "externalId": "00u4" }"""))
        }, Ct).AsTask());
        Assert.Equal(FailureCode.Unauthenticated, refused.Code);
        var verification = host.Services.GetRequiredService<SnapshotStore<Guid, ScimVerificationWorkspace>>();
        await Eventual.UntilAsync(async () => (await verification.GetAsync(fixture.Tenant, Ct)) is { } workspace && !workspace.Accepts(directory, hash, DateTimeOffset.UtcNow),
            "the detachment to reach the endpoint's credentials", TimeSpan.FromSeconds(30));
        await AssertFailsAsync(FailureCode.NotFound, () => gateway.InvokeAsync(new GetScimDetachmentRequest { DirectoryId = directory }, Admin(fixture), Ct));
    }

    [Fact]
    public async Task Provisioning_set_up_again_after_detachment_adopts_the_same_people_and_keeps_their_local_suspensions()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var connection = await AddConnectionAsync(fixture, Okta, SignInTemplate.Okta);
        await using (var db = fixture.SystemDb())
        {
            db.ExternalIdentities.Add(new() { ActorId = fixture.Actor, Issuer = IdentityFixture.Issuer, Subject = "admin", VerifiedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        const string Tester = """{ "userName": "tester@acme.test", "externalId": "00u1" }""";
        const string Ivy = """{ "userName": "ivy@acme.test", "externalId": "00u2", "displayName": "Ivy" }""";
        const string Dan = """{ "userName": "dan@acme.test", "externalId": "00u3", "displayName": "Dan" }""";
        var (first, hash) = await SyncingAsync(gateway, fixture, connection, Tester, "00u1");
        var tester = TesterActor(fixture, first);
        var ivy = await CreateUserAsync(gateway, fixture, first, hash, Ivy);
        var dan = await CreateUserAsync(gateway, fixture, first, hash, Dan);
        Assert.Null((await gateway.InvokeSystemAsync(new PatchScimUser
        {
            TenantId = fixture.Tenant, DirectoryId = first, CredentialHash = hash, Origin = Origin(), UserId = ivy.User,
            Operations = ScimUserJson.Patch(JsonNode.Parse("""{ "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"], "Operations": [{ "op": "replace", "path": "active", "value": false }] }"""))
        }, Ct)).Problem);
        Assert.Null((await gateway.InvokeSystemAsync(new DeleteScimUser
            { TenantId = fixture.Tenant, DirectoryId = first, CredentialHash = hash, Origin = Origin(), UserId = dan.User }, Ct)).Problem);
        var preview = await gateway.InvokeAsync(new GetScimDetachmentRequest { DirectoryId = first }, Admin(fixture), Ct);
        await gateway.InvokeAsync(new DetachScimDirectoryRequest
            { DirectoryId = first, ExpectedRevision = await DirectoryRevisionAsync(fixture, first), ExpectedAccessRevision = preview.AccessRevision }, Admin(fixture), Ct);
        await using (var db = fixture.SystemDb())
        {
            // Its live users end at the detachment time; Dan's tombstone keeps the time of the deletion.
            var detachedAt = (await db.ScimDirectories.IgnoreQueryFilters().SingleAsync(x => x.DirectoryId == first, Ct)).DetachedAt;
            var users = await db.ScimDirectoryUsers.IgnoreQueryFilters().Where(x => x.DirectoryId == first).ToDictionaryAsync(x => x.ActorId!.Value, Ct);
            Assert.Equal(3, users.Count);
            Assert.Equal((detachedAt, 2L), (users[tester].DeletedAt, users[tester].Revision));
            Assert.Equal(detachedAt, users[ivy.Actor].DeletedAt);
            Assert.NotNull(users[dan.Actor].DeletedAt);
            Assert.True(users[dan.Actor].DeletedAt < detachedAt);
        }

        // Setting up provisioning again on the same connection adopts the same people.
        var (second, again) = await SyncingAsync(gateway, fixture, connection, Tester, "00u1");
        Assert.Equal(tester, TesterActor(fixture, second));
        Assert.Equal(ivy.Actor, (await CreateUserAsync(gateway, fixture, second, again, Ivy)).Actor);
        Assert.Equal(dan.Actor, (await CreateUserAsync(gateway, fixture, second, again, Dan)).Actor);
        await using (var db = fixture.SystemDb())
        {
            var members = await db.Memberships.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant).ToDictionaryAsync(x => x.ActorId, Ct);
            Assert.Equal(((Guid?)second, MembershipState.Active, (DateTimeOffset?)null),
                (members[tester].SourceDirectoryId, members[tester].State, members[tester].RemovedAt));
            // The suspensions detachment set stay: Ivy is adopted and Dan restored, both suspended in Corfedo.
            Assert.Equal(((Guid?)second, MembershipState.Suspended, (DateTimeOffset?)null),
                (members[ivy.Actor].SourceDirectoryId, members[ivy.Actor].State, members[ivy.Actor].RemovedAt));
            Assert.Equal(((Guid?)second, MembershipState.Suspended, (DateTimeOffset?)null),
                (members[dan.Actor].SourceDirectoryId, members[dan.Actor].State, members[dan.Actor].RemovedAt));
        }
        Assert.Equal(new[] { fixture.Actor, fixture.OtherActor, tester }.Order(), await EffectiveMembersAsync(fixture));
        Assert.Equal(AccessAdmission.Suspended, (await AdmitAsync(gateway, fixture, ivy.Actor)).Admission);
        Assert.Equal(AccessAdmission.Suspended, (await AdmitAsync(gateway, fixture, dan.Actor)).Admission);
    }

    [Fact]
    public async Task Detaching_is_refused_while_no_administrator_could_sign_in_afterwards()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var connection = await AddConnectionAsync(fixture, Okta, SignInTemplate.Okta);
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var (directory, _) = await SyncingAsync(gateway, fixture, connection, """{ "userName": "tester@acme.test", "externalId": "00u1" }""", "00u1");
        var tester = TesterActor(fixture, directory);
        var revision = await DirectoryRevisionAsync(fixture, directory);
        var preview = await gateway.InvokeAsync(new GetScimDetachmentRequest { DirectoryId = directory }, Admin(fixture), Ct);
        var detach = new DetachScimDirectoryRequest { DirectoryId = directory, ExpectedRevision = revision, ExpectedAccessRevision = preview.AccessRevision };
        // The administrator has no identity an authentication has proven. The refusal rolls back every change, the bulk end of the
        // directory's users included.
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(detach, Admin(fixture), Ct));
        await using (var db = fixture.SystemDb())
        {
            Assert.Equal(ScimDirectoryState.Syncing, (await db.ScimDirectories.IgnoreQueryFilters().SingleAsync(x => x.DirectoryId == directory, Ct)).State);
            var user = await db.ScimDirectoryUsers.IgnoreQueryFilters().SingleAsync(x => x.DirectoryId == directory, Ct);
            Assert.Equal((null, tester), (user.DeletedAt, user.ActorId));
            Assert.Equal((Guid?)directory, (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.ActorId == tester, Ct))
                .SourceDirectoryId);
            Assert.False(await db.ScimDirectoryCredentials.IgnoreQueryFilters().AnyAsync(x => x.DirectoryId == directory && x.RevokedAt != null, Ct));
            Assert.False(await db.AuditEvents.IgnoreQueryFilters().AnyAsync(x => x.Action == AuditActions.ScimDirectoryDetached.Name, Ct));
            db.ExternalIdentities.Add(new() { ActorId = fixture.Actor, Issuer = IdentityFixture.Issuer, Subject = "admin", VerifiedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        Assert.Equal(revision + 1, (await gateway.InvokeAsync(detach, Admin(fixture), Ct)).Revision);
        await using var check = fixture.SystemDb();
        Assert.NotNull((await check.ScimDirectoryUsers.IgnoreQueryFilters().SingleAsync(x => x.DirectoryId == directory, Ct)).DeletedAt);
    }

    private static RequestOrigin Origin() => new() { CorrelationId = Guid.NewGuid() };

    private static async Task<(Guid User, Guid Actor)> CreateUserAsync(OperationInvoker gateway, IdentityFixture fixture, Guid directory, byte[] hash, string json)
    {
        var created = await gateway.InvokeSystemAsync(new CreateScimUser
            { TenantId = fixture.Tenant, DirectoryId = directory, CredentialHash = hash, Origin = Origin(), Values = ScimUserJson.Values(JsonNode.Parse(json)) }, Ct);
        Assert.Null(created.Problem);
        await using var db = fixture.SystemDb();
        return (created.User!.UserId, (await db.ScimDirectoryUsers.IgnoreQueryFilters().SingleAsync(x => x.UserId == created.User.UserId, Ct)).ActorId!.Value);
    }

    private static async Task<Guid> GroupIdAsync(IdentityFixture fixture, string name)
    {
        await using var db = fixture.SystemDb();
        return await db.Groups.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant && x.Name == name).Select(x => x.GroupId).SingleAsync(Ct);
    }

    private static async Task<Guid> UserIdAsync(IdentityFixture fixture, Guid actor)
    {
        await using var db = fixture.SystemDb();
        return await db.ScimDirectoryUsers.IgnoreQueryFilters().Where(x => x.ActorId == actor && x.DeletedAt == null).Select(x => x.UserId).SingleAsync(Ct);
    }
}
