using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Features.Tests.Access;

[Trait("Category", "Integration")]
public sealed class AdmissionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Sign_ins_meeting_the_working_conditions_become_members_and_others_do_not()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        Guid admitted = Guid.NewGuid(), refused = Guid.NewGuid(), unlinked = Guid.NewGuid(), migrated = Guid.NewGuid(), removed = Guid.NewGuid(), issued = Guid.NewGuid(),
            keptOut = Guid.NewGuid();
        await using (var db = fixture.SystemDb())
        {
            (await db.SignInConnectionRevisions.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == fixture.Connection, Ct)).AdmissionConditions =
                [new() { Claim = "groups", Kind = SignInConditionKind.Contains, Value = "engineering" }];
            db.Actors.AddRange(new Actor { ActorId = admitted }, new Actor { ActorId = refused }, new Actor { ActorId = unlinked }, new Actor { ActorId = migrated }, new Actor { ActorId = removed },
                new Actor { ActorId = issued }, new Actor { ActorId = keptOut });
            db.Memberships.AddRange(new TenantMembership { TenantId = fixture.Tenant, ActorId = fixture.OtherActor, State = MembershipState.Suspended },
                new TenantMembership { TenantId = fixture.Tenant, ActorId = removed, Role = MembershipRole.Administrator,
                    PersonalApiKeys = MemberApiKeyPolicy.Denied, RemovedAt = DateTimeOffset.UtcNow },
                new TenantMembership { TenantId = fixture.Tenant, ActorId = keptOut, State = MembershipState.Suspended, RemovedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var engineering = new SessionAdmissionClaim { Claim = "groups", Count = 2, Values = ["engineering"] };

        var first = await AdmitAsync(gateway, fixture, admitted, fixture.Connection, [engineering]);
        Assert.Equal((AccessAdmission.Admitted, 2L), (first.Admission, first.AccessRevision));
        Assert.Equal(AccessAdmission.Member, (await AdmitAsync(gateway, fixture, admitted, fixture.Connection, [engineering])).Admission);
        // A removed member is admitted again on the same row, as a new active Member.
        Assert.Equal(AccessAdmission.Admitted, (await AdmitAsync(gateway, fixture, removed, fixture.Connection, [engineering])).Admission);
        // A removed member whose suspension was kept stays out.
        Assert.Equal(AccessAdmission.Suspended, (await AdmitAsync(gateway, fixture, keptOut, fixture.Connection, [engineering])).Admission);
        Assert.Equal(AccessAdmission.NotAdmitted, (await AdmitAsync(gateway, fixture, refused, fixture.Connection,
            [new() { Claim = "groups", Count = 1, Values = [] }])).Admission);
        Assert.Equal(AccessAdmission.Suspended, (await AdmitAsync(gateway, fixture, fixture.OtherActor, fixture.Connection, [engineering])).Admission);
        Assert.Equal(AccessAdmission.Member, (await AdmitAsync(gateway, fixture, fixture.Actor, fixture.Connection, [])).Admission);
        Assert.Equal(AccessAdmission.NotAdmitted, (await AdmitAsync(gateway, fixture, unlinked, fixture.OtherConnection, [engineering])).Admission);
        // The issuer admits on the Issuer channel whichever flow started the sign-in; it cannot assert the Browser channel, and Web cannot admit.
        var issuer = Workloads.Caller(PlatformRole.Issuer)!;
        var signedIn = Caller(fixture, issued, await NewSessionAsync(fixture, issued, fixture.Connection, [engineering]));
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(new AdmitMembershipRequest(), new(issuer, signedIn), Ct).AsTask())).Code);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(new AdmitMembershipRequest(), Trusted(signedIn), Ct).AsTask())).Code);
        var viaIssuer = signedIn with { Provenance = signedIn.Provenance with { Channel = InvocationChannel.Issuer, Origin = InvocationChannel.Issuer } };
        Assert.Equal(AccessAdmission.Admitted, (await gateway.InvokeAsync(new AdmitMembershipRequest(), new(issuer, viaIssuer), Ct)).Admission);
        Assert.Equal(AccessAdmission.Member, (await gateway.InvokeAsync(new AdmitMembershipRequest(), new(issuer, viaIssuer), Ct)).Admission);
        // Admission is exposed only to the Issuer channel, whose credential reference is the session.
        var api = Caller(fixture, migrated, await NewSessionAsync(fixture, migrated, fixture.Connection, [engineering]));
        api = api with { Provenance = api.Provenance with { Channel = InvocationChannel.Api } };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(new AdmitMembershipRequest(), Trusted(api), Ct).AsTask())).Code);
        // A connection whose identity revision moved past the session's, or a disabled one, admits nobody.
        await ChangeConnectionAsync(fixture, x => x.IdentityRevision = 2);
        Assert.Equal(AccessAdmission.NotAdmitted, (await AdmitAsync(gateway, fixture, migrated, fixture.Connection, [engineering])).Admission);
        await ChangeConnectionAsync(fixture, x => { x.IdentityRevision = 1; x.State = SignInConnectionState.Disabled; });
        Assert.Equal(AccessAdmission.NotAdmitted, (await AdmitAsync(gateway, fixture, migrated, fixture.Connection, [engineering])).Admission);

        await using var check = fixture.SystemDb();
        var memberships = await check.Memberships.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant).ToDictionaryAsync(x => x.ActorId, Ct);
        Assert.Equal((MembershipRole.Member, MembershipState.Active), (memberships[admitted].Role, memberships[admitted].State));
        Assert.Equal((MembershipRole.Member, MembershipState.Active, MemberApiKeyPolicy.Inherit, (DateTimeOffset?)null),
            (memberships[removed].Role, memberships[removed].State, memberships[removed].PersonalApiKeys, memberships[removed].RemovedAt));
        Assert.Equal(MembershipState.Suspended, memberships[fixture.OtherActor].State);
        Assert.Equal((MembershipState.Suspended, true), (memberships[keptOut].State, memberships[keptOut].RemovedAt is not null));
        // Admitting and confirming an active member records the sign-in; a suspended member's sign-in is not recorded.
        foreach (var actor in new[] { admitted, removed, fixture.Actor })
        {
            Assert.Equal(fixture.Connection, memberships[actor].LastSignInConnectionId);
            Assert.InRange(memberships[actor].LastSignInAt!.Value, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow);
        }
        Assert.Equal(((Guid?)null, (DateTimeOffset?)null), (memberships[fixture.OtherActor].LastSignInConnectionId, memberships[fixture.OtherActor].LastSignInAt));
        Assert.Equal((MembershipRole.Member, MembershipState.Active), (memberships[issued].Role, memberships[issued].State));
        Assert.DoesNotContain(refused, memberships.Keys);
        Assert.DoesNotContain(unlinked, memberships.Keys);
        Assert.DoesNotContain(migrated, memberships.Keys);
        Assert.Equal(["membership.admitted", "membership.admitted", "membership.admitted"],
            await check.AuditEvents.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant).Select(x => x.Action).ToListAsync(Ct));
        Assert.Equal(4, (await check.TenantAccessStates.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant, Ct)).Revision);
    }

    [Fact]
    public async Task Members_show_email_only_from_the_workspaces_working_connections_with_the_last_sign_in_and_groups()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        Guid shared = Guid.NewGuid(), preferring = Guid.NewGuid(), draft = Guid.NewGuid();
        var signedIn = new DateTimeOffset(2026, 10, 18, 9, 30, 0, TimeSpan.Zero);
        using var encryption = new SecretEncryption("test", new Dictionary<string, byte[]> { ["test"] = new byte[32] });
        await using (var db = fixture.SystemDb())
        {
            var secrets = new SecretStorage(db, encryption);
            // Another workspace's issuer, and a draft of this workspace naming yet another one, contribute no email.
            SignInConnectionSeed.Add(db, secrets, fixture.OtherTenant, Guid.NewGuid(), "https://b.example.test", "web");
            var unactivated = SignInConnectionSeed.Add(db, secrets, fixture.Tenant, draft, "https://draft.example.test", "web", allowed: false);
            (unactivated.State, unactivated.WorkingRevision, unactivated.CandidateRevision) = (SignInConnectionState.Draft, null, 1);
            db.Actors.AddRange(new Actor { ActorId = shared }, new Actor { ActorId = preferring });
            var member = await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.Actor, Ct);
            (member.Role, member.LastSignInAt, member.LastSignInConnectionId) = (MembershipRole.Administrator, signedIn, fixture.Connection);
            db.Memberships.AddRange(new TenantMembership { TenantId = fixture.Tenant, ActorId = shared },
                new TenantMembership { TenantId = fixture.Tenant, ActorId = preferring, LastSignInAt = signedIn, LastSignInConnectionId = fixture.OtherConnection });
            db.ExternalIdentities.AddRange(
                new ExternalIdentity { Issuer = IdentityFixture.Issuer, Subject = "a", ActorId = fixture.Actor, Email = "a@tenant-a.test" },
                new ExternalIdentity { Issuer = "https://b.example.test", Subject = "a", ActorId = fixture.Actor, Email = "a@tenant-b.test" },
                new ExternalIdentity { Issuer = "https://b.example.test", Subject = "shared", ActorId = shared, Email = "shared@tenant-b.test" },
                new ExternalIdentity { Issuer = "https://draft.example.test", Subject = "shared", ActorId = shared, Email = "shared@draft.test" },
                new ExternalIdentity { Issuer = IdentityFixture.Issuer, Subject = "preferring", ActorId = preferring, Email = "first@tenant-a.test" },
                new ExternalIdentity { Issuer = "https://other.example.test", Subject = "preferring", ActorId = preferring, Email = "second@tenant-a.test" });
            (await db.Groups.IgnoreQueryFilters().SingleAsync(x => x.GroupId == fixture.Group, Ct)).Name = "Engineering";
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();

        var members = (await gateway.InvokeAsync(new ListMembersRequest { Limit = 50 }, Trusted(fixture.Authority), Ct)).Members.ToDictionary(x => x.ActorId);
        Assert.Equal(("a@tenant-a.test", "Sign in", signedIn), (members[fixture.Actor].Email, members[fixture.Actor].SignInConnectionName,
            members[fixture.Actor].LastSignInAt!.Value));
        Assert.Equal([("Engineering", fixture.Group)], members[fixture.Actor].Groups.Select(x => (x.Name, x.GroupId)));
        Assert.Equal(("second@tenant-a.test", "Other"), (members[preferring].Email, members[preferring].SignInConnectionName));
        Assert.Equal(((string?)null, (string?)null, (DateTimeOffset?)null), (members[shared].Email, members[shared].SignInConnectionName, members[shared].LastSignInAt));
        Assert.Empty(members[shared].Groups);
    }

    [Fact]
    public async Task Admission_reconciles_only_the_sign_in_connections_live_claims_groups_of_active_members()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        Guid joining = Guid.NewGuid(), suspended = Guid.NewGuid(), visitors = Guid.NewGuid(), engineering = Guid.NewGuid(), elsewhere = Guid.NewGuid(),
            deleted = Guid.NewGuid();
        await using (var db = fixture.SystemDb())
        {
            db.Actors.AddRange(new Actor { ActorId = joining }, new Actor { ActorId = suspended });
            db.Memberships.AddRange(new TenantMembership { TenantId = fixture.Tenant, ActorId = fixture.OtherActor },
                new TenantMembership { TenantId = fixture.Tenant, ActorId = suspended, State = MembershipState.Suspended });
            foreach (var (group, connection, isDeleted) in new[] { (visitors, fixture.Connection, false), (engineering, fixture.Connection, false),
                         (elsewhere, fixture.OtherConnection, false), (deleted, fixture.Connection, true) })
                db.Groups.Add(new Group { GroupId = group, TenantId = fixture.Tenant, Name = group.ToString("N"), IsDeleted = isDeleted,
                    SourceKind = GroupSourceKind.SignInClaims, SourceConnectionId = connection });
            await db.SaveChangesAsync(Ct);
            db.GroupClaimValues.AddRange(new[] { (visitors, "visitors"), (engineering, "engineering"), (elsewhere, "engineering"), (deleted, "visitors") }
                .Select(x => new GroupClaimValue { TenantId = fixture.Tenant, GroupId = x.Item1, ClaimValue = x.Item2 }));
            // The members of another connection's group and of a deleted group stay as they are.
            db.GroupMembers.AddRange(new GroupMember { TenantId = fixture.Tenant, GroupId = engineering, ActorId = fixture.Actor },
                new GroupMember { TenantId = fixture.Tenant, GroupId = elsewhere, ActorId = fixture.Actor },
                new GroupMember { TenantId = fixture.Tenant, GroupId = engineering, ActorId = suspended });
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();

        // A confirmed member leaves the groups whose values the sign-in did not carry and joins the others; a new member joins.
        var confirmed = await AdmitAsync(gateway, fixture, fixture.Actor, fixture.Connection, [], ["visitors"]);
        Assert.Equal(AccessAdmission.Member, confirmed.Admission);
        Assert.Equal(AccessAdmission.Admitted, (await AdmitAsync(gateway, fixture, joining, fixture.Connection, [], ["visitors", "engineering"])).Admission);
        // Without a groups claim, suspended, or unchanged: nothing is reconciled and the access revision stays.
        Assert.Equal(AccessAdmission.Member, (await AdmitAsync(gateway, fixture, fixture.OtherActor, fixture.Connection, [], null)).Admission);
        Assert.Equal(AccessAdmission.Suspended, (await AdmitAsync(gateway, fixture, suspended, fixture.Connection, [], [])).Admission);
        Assert.Equal(confirmed.AccessRevision + 1, (await AdmitAsync(gateway, fixture, fixture.Actor, fixture.Connection, [], ["visitors"])).AccessRevision);

        await using var check = fixture.SystemDb();
        var members = await check.GroupMembers.IgnoreQueryFilters().Select(x => new { x.ActorId, x.GroupId }).ToListAsync(Ct);
        // The fixture's manual group keeps its member too.
        Assert.Equal(new[] { visitors, elsewhere, fixture.Group }.Order(), members.Where(x => x.ActorId == fixture.Actor).Select(x => x.GroupId).Order());
        Assert.Equal(new[] { visitors, engineering }.Order(), members.Where(x => x.ActorId == joining).Select(x => x.GroupId).Order());
        Assert.Equal([engineering], members.Where(x => x.ActorId == suspended).Select(x => x.GroupId));
        Assert.DoesNotContain(members, x => x.GroupId == deleted || x.ActorId == fixture.OtherActor);
        Assert.Equal(["group.member.added", "group.member.added", "group.member.added", "group.member.removed", "membership.admitted"],
            await check.AuditEvents.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant).Select(x => x.Action).OrderBy(x => x).ToListAsync(Ct));
        Assert.True(await check.ChangeFeed.AnyAsync(x => x.Kind == ChangeKind.GroupAccess && x.Key == visitors.ToString("D"), Ct));
    }

    [Fact]
    public async Task Sessions_carry_the_membership_credential_revision_and_one_authenticated_while_suspended_never_becomes_usable()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var newcomer = Guid.NewGuid();
        await using (var db = fixture.SystemDb())
        {
            db.Actors.Add(new Actor { ActorId = newcomer });
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        Task<AdmitMembershipResponse> Admit(Guid actor, Guid session) =>
            gateway.InvokeAsync(new AdmitMembershipRequest(), AccessTransport.IssuerCompletion(Caller(fixture, actor, session)), Ct).AsTask();

        // A session authenticated without a membership records none; admission records the new membership's revision on it.
        var first = await NewSessionAsync(fixture, newcomer, fixture.Connection, []);
        Assert.Null(await CredentialRevisionAsync(fixture, first));
        Assert.Equal(AccessAdmission.Admitted, (await Admit(newcomer, first)).Admission);
        var confirmed = await Admit(newcomer, first);
        Assert.Equal(AccessAdmission.Member, confirmed.Admission);
        Assert.Equal(1L, await CredentialRevisionAsync(fixture, first));
        await using (var db = fixture.SystemDb())
            Assert.True(await db.ChangeFeed.AnyAsync(x => x.Kind == ChangeKind.SessionSecurity && x.Key == first.ToString("D"), Ct));

        // A session authenticated while the member is suspended records the suspended revision; activation advances it again.
        var change = new ChangeMembershipRequest
        {
            ActorId = fixture.OtherActor, Role = AccessMemberRole.Member, State = AccessMemberState.Suspended, ExpectedAccessRevision = confirmed.AccessRevision
        };
        var suspended = await gateway.InvokeAsync(change, Trusted(fixture.Authority), Ct);
        var during = await NewSessionAsync(fixture, fixture.OtherActor, fixture.Connection, []);
        Assert.Equal(AccessAdmission.Suspended, (await Admit(fixture.OtherActor, during)).Admission);
        await gateway.InvokeAsync(change with { State = AccessMemberState.Active, ExpectedAccessRevision = suspended.AccessRevision }, Trusted(fixture.Authority), Ct);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => Admit(fixture.OtherActor, during))).Code);
        Assert.Equal(2L, await CredentialRevisionAsync(fixture, during));
        // Signing in again records the current revision.
        Assert.Equal(AccessAdmission.Member, (await Admit(fixture.OtherActor, await NewSessionAsync(fixture, fixture.OtherActor, fixture.Connection, []))).Admission);
    }

    [Fact]
    public async Task Directories_withhold_admission_with_their_reason_and_a_deleted_directory_user_keeps_the_person_out_until_detachment()
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        Guid deactivated = Guid.NewGuid(), deleted = Guid.NewGuid(), uncovered = Guid.NewGuid(), managing = Guid.NewGuid(), requiring = Guid.NewGuid();
        await using (var db = fixture.SystemDb())
        {
            var now = DateTimeOffset.UtcNow;
            ScimDirectory Directory(Guid id, Guid connection, string issuer, ScimDirectoryState state) => new()
            {
                TenantId = fixture.Tenant, DirectoryId = id, ConnectionId = connection, Preset = SignInTemplate.Okta, State = state, Issuer = issuer,
                SubjectMapping = SignInSubjectMapping.Subject, CreatedAt = now, CreatedByActorId = fixture.Actor, ProvenAt = now, ProvenByActorId = fixture.Actor,
                ProvenIdentityRevision = 1, ProvenUserId = Guid.NewGuid()
            };
            ScimDirectoryUser User(Guid actor, bool active, bool deletedUser) => new()
            {
                TenantId = fixture.Tenant, DirectoryId = managing, UserId = Guid.NewGuid(), UserName = actor.ToString("N"), UserNameKey = actor.ToString("N"),
                ExternalId = actor.ToString("N"), Subject = actor.ToString("N"), ActorId = actor, Active = active, CreatedAt = now, UpdatedAt = now,
                DeletedAt = deletedUser ? now : null
            };
            db.ScimDirectories.AddRange(Directory(managing, fixture.Connection, IdentityFixture.Issuer, ScimDirectoryState.Syncing),
                Directory(requiring, fixture.OtherConnection, "https://other.example.test", ScimDirectoryState.Required));
            db.Actors.AddRange(new Actor { ActorId = deactivated }, new Actor { ActorId = deleted }, new Actor { ActorId = uncovered });
            db.Memberships.AddRange(new TenantMembership { TenantId = fixture.Tenant, ActorId = deactivated, SourceDirectoryId = managing },
                new TenantMembership { TenantId = fixture.Tenant, ActorId = deleted, SourceDirectoryId = managing, RemovedAt = now },
                new TenantMembership { TenantId = fixture.Tenant, ActorId = uncovered });
            db.ScimDirectoryUsers.AddRange(User(deactivated, active: false, deletedUser: false), User(deleted, active: true, deletedUser: true));
            // The person has an identity in the requiring directory's population and no directory user there.
            db.ExternalIdentities.Add(new() { ActorId = uncovered, Issuer = "https://other.example.test", Subject = "uncovered" });
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();

        Assert.Equal(AccessAdmission.DirectoryDeactivated, (await AdmitAsync(gateway, fixture, deactivated, fixture.Connection, [])).Admission);
        Assert.Equal(AccessAdmission.NotProvisioned, (await AdmitAsync(gateway, fixture, uncovered, fixture.Connection, [])).Admission);
        Assert.Equal(AccessAdmission.RemovedByDirectory, (await AdmitAsync(gateway, fixture, deleted, fixture.Connection, [])).Admission);
        await using (var db = fixture.SystemDb())
        {
            Assert.All(await db.Memberships.IgnoreQueryFilters().Where(x => x.ActorId == deactivated || x.ActorId == uncovered).ToListAsync(Ct),
                x => Assert.Null(x.LastSignInAt));
            Assert.NotNull((await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.ActorId == deleted, Ct)).RemovedAt);
            var directory = await db.ScimDirectories.IgnoreQueryFilters().SingleAsync(x => x.DirectoryId == managing, Ct);
            (directory.State, directory.DetachedAt) = (ScimDirectoryState.Detached, DateTimeOffset.UtcNow);
            await db.SaveChangesAsync(Ct);
        }
        // Once the directory is detached, the person is admitted as any removed member is.
        Assert.Equal(AccessAdmission.Admitted, (await AdmitAsync(gateway, fixture, deleted, fixture.Connection, [])).Admission);
    }

    private static async Task<long?> CredentialRevisionAsync(IdentityFixture fixture, Guid session)
    {
        await using var db = fixture.SystemDb();
        return await db.AuthenticationSessions.IgnoreQueryFilters().Where(x => x.SessionId == session).Select(x => x.CredentialRevision).SingleAsync(Ct);
    }

    private static async Task<AdmitMembershipResponse> AdmitAsync(OperationInvoker gateway, IdentityFixture fixture, Guid actor, Guid connection,
        List<SessionAdmissionClaim> claims, string[]? groups = null) =>
        await gateway.InvokeAsync(new AdmitMembershipRequest(),
            AccessTransport.IssuerCompletion(Caller(fixture, actor, await NewSessionAsync(fixture, actor, connection, claims, groups))), Ct);

    private static async Task<Guid> NewSessionAsync(IdentityFixture fixture, Guid actor, Guid connection, List<SessionAdmissionClaim> claims, string[]? groups = null)
    {
        var session = Guid.NewGuid();
        await using var db = fixture.SystemDb();
        // Authentication records the membership's credential revision, or none without a membership.
        var revision = await db.Memberships.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant && x.ActorId == actor)
            .Select(x => (long?)x.CredentialRevision).SingleOrDefaultAsync(Ct);
        db.AuthenticationSessions.Add(new() { SessionId = session, ActorId = actor, ConnectionId = connection, TenantId = fixture.Tenant, ActorSecurityRevision = 1,
            IdentityRevision = 1, CredentialRevision = revision, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1), AdmissionClaims = claims, GroupClaimValues = groups });
        await db.SaveChangesAsync(Ct);
        return session;
    }

    private static async Task ChangeConnectionAsync(IdentityFixture fixture, Action<SignInConnection> change)
    {
        await using var db = fixture.SystemDb();
        change(await db.SignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == fixture.Connection, Ct));
        await db.SaveChangesAsync(Ct);
    }

    private static InvocationAuthority Caller(IdentityFixture fixture, Guid actor, Guid session) => fixture.Authority with
    {
        ActorId = actor, ContinuityId = session, Provenance = fixture.Authority.Provenance with { CredentialReference = session }
    };

    private static TrustedInvocation Trusted(InvocationAuthority caller) => new(AccessTransport.TestSender(), caller);

    private static async Task<IHost> StartAsync(IdentityFixture fixture)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway);
        await host.StartAsync(Ct);
        return host;
    }
}
