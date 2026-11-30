using System.Text.Json.Nodes;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Access.Scim;
using Corfedo.Features.Access.Scim.Endpoint;
using Corfedo.Features.Access.Scim.Users;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Features.Tests.Access.Scim;

/// <summary>
/// The application of a directory's staged users, which the scim role's job runs once the directory starts syncing, in a host composed of
/// every role.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ScimProvisioningTests
{
    private const string Issuer = "https://okta.example.test";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Staged_users_are_applied_when_the_directory_starts_syncing_and_one_that_cannot_be_applied_stays_staged()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var connection = await AddConnectionAsync(fixture, Issuer);
        Guid existing = Guid.NewGuid(), elsewhere = Guid.NewGuid(), twice = Guid.NewGuid();
        await using (var db = fixture.SystemDb())
        {
            // A locally suspended member, a person another directory of the workspace already provisions, and a person with two identities
            // in the directory's population.
            db.Actors.AddRange(new Actor { ActorId = existing }, new Actor { ActorId = elsewhere }, new Actor { ActorId = twice });
            db.ExternalIdentities.AddRange(new ExternalIdentity { ActorId = existing, Issuer = Issuer, Subject = "00u2", DisplayName = "Bo from sign-in" },
                new ExternalIdentity { ActorId = elsewhere, Issuer = Issuer, Subject = "00u3" }, new ExternalIdentity { ActorId = twice, Issuer = Issuer, Subject = "00u4" },
                new ExternalIdentity { ActorId = twice, Issuer = Issuer, Subject = "00u5" });
            db.Memberships.Add(new() { TenantId = fixture.Tenant, ActorId = existing, State = MembershipState.Suspended });
            var other = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            db.ScimDirectories.Add(new()
            {
                TenantId = fixture.Tenant, DirectoryId = other, ConnectionId = fixture.Connection, Preset = SignInTemplate.Generic, State = ScimDirectoryState.Syncing,
                Issuer = IdentityFixture.Issuer, SubjectMapping = SignInSubjectMapping.Subject, CreatedAt = now, CreatedByActorId = fixture.Actor, ProvenAt = now,
                ProvenByActorId = fixture.Actor, ProvenIdentityRevision = 1, ProvenUserId = Guid.NewGuid()
            });
            db.ScimDirectoryUsers.Add(new()
            {
                TenantId = fixture.Tenant, DirectoryId = other, UserId = Guid.NewGuid(), UserName = "elsewhere", UserNameKey = "elsewhere", ExternalId = "e1",
                Subject = "e1", ActorId = elsewhere, CreatedAt = now, UpdatedAt = now
            });
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var directory = await gateway.InvokeAsync(new CreateScimDirectoryRequest { ConnectionId = connection }, Admin(fixture), Ct);
        var hash = ScimCredentials.Hash((await gateway.InvokeAsync(new CreateScimCredentialRequest { DirectoryId = directory.DirectoryId }, Admin(fixture), Ct)).Token)!;
        var ann = await StageAsync(gateway, fixture, directory.DirectoryId, hash, """{ "userName": "ann@acme.test", "externalId": "00u1", "name": { "givenName": "Ann", "familyName": "Lee" } }""");
        var bo = await StageAsync(gateway, fixture, directory.DirectoryId, hash, """{ "userName": "bo@acme.test", "externalId": "00u2", "displayName": "Bo" }""");
        var taken = await StageAsync(gateway, fixture, directory.DirectoryId, hash, """{ "userName": "cy@acme.test", "externalId": "00u3" }""");
        var first = await StageAsync(gateway, fixture, directory.DirectoryId, hash, """{ "userName": "di@acme.test", "externalId": "00u4" }""");
        var second = await StageAsync(gateway, fixture, directory.DirectoryId, hash, """{ "userName": "di.two@acme.test", "externalId": "00u5" }""");
        var proven = await gateway.InvokeAsync(new RecordScimProofRequest { DirectoryId = directory.DirectoryId, ConnectionId = connection, Revision = 1, Subject = "00u1" },
            AccessTransport.IssuerCompletion(fixture.Authority), Ct);
        await gateway.InvokeAsync(new SetScimDirectoryStateRequest
            { DirectoryId = directory.DirectoryId, ExpectedRevision = proven.Revision, State = AccessScimState.Syncing }, Admin(fixture), Ct);

        await Eventual.UntilAsync(async () =>
        {
            await using var db = fixture.SystemDb();
            return await db.ScimRequestProblems.IgnoreQueryFilters().CountAsync(x => x.DirectoryId == directory.DirectoryId, Ct) == 2
                && await db.ScimDirectoryUsers.IgnoreQueryFilters().CountAsync(x => x.DirectoryId == directory.DirectoryId && x.ActorId != null, Ct) == 3;
        }, "the directory's staged users to be applied", TimeSpan.FromSeconds(30));
        await using (var db = fixture.SystemDb())
        {
            var users = await db.ScimDirectoryUsers.IgnoreQueryFilters().Where(x => x.DirectoryId == directory.DirectoryId).ToDictionaryAsync(x => x.UserId, Ct);
            // A person without an identity gets a user actor and an identity that their first sign-in proves.
            var created = users[ann].ActorId!.Value;
            var identity = await db.ExternalIdentities.IgnoreQueryFilters().SingleAsync(x => x.ActorId == created, Ct);
            Assert.Equal((Issuer, "00u1", (DateTimeOffset?)null), (identity.Issuer, identity.Subject, identity.VerifiedAt));
            var members = await db.Memberships.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant).ToDictionaryAsync(x => x.ActorId, Ct);
            Assert.Equal((MembershipRole.Member, MembershipState.Active, (Guid?)directory.DirectoryId, "Ann Lee"),
                (members[created].Role, members[created].State, members[created].SourceDirectoryId, members[created].DisplayName));
            // An existing member is adopted and keeps its local suspension; the directory names it.
            Assert.Equal(existing, users[bo].ActorId);
            Assert.Equal((MembershipState.Suspended, (Guid?)directory.DirectoryId, "Bo"),
                (members[existing].State, members[existing].SourceDirectoryId, members[existing].DisplayName));
            // One live directory user per membership: the person another directory provisions, and the second user of a person applied earlier
            // in the same batch, stay staged with a problem each.
            Assert.Equal(((Guid?)null, (Guid?)twice, (Guid?)null), (users[taken].ActorId, users[first].ActorId, users[second].ActorId));
            var problems = await db.ScimRequestProblems.IgnoreQueryFilters().Where(x => x.DirectoryId == directory.DirectoryId)
                .Select(x => new { x.Cause, x.ResourceId, x.SubjectName, x.Method, x.Path, x.Status }).ToListAsync(Ct);
            Assert.Equal(new[] { (taken, "cy@acme.test"), (second, "di.two@acme.test") }.Select(x => (ScimProblemCause.ProvisionedElsewhere, (Guid?)x.Item1, x.Item2, "APPLY",
                $"/scim/v2/{directory.DirectoryId:D}/Users/{x.Item1:D}", 409)).Order(),
                problems.Select(x => (x.Cause, x.ResourceId, x.SubjectName!, x.Method, x.Path, x.Status)).Order());
            var provisioned = await db.AuditEvents.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant && x.Action == "scim.user.provisioned").ToListAsync(Ct);
            Assert.Equal([(AuditSourceKind.Worker, ScimUserApplication.JobKind)], provisioned.Select(x => (x.Source, x.SourceName)).Distinct());
            Assert.Equal(new[] { created, existing, twice }.Order(), provisioned.Select(x => Guid.Parse(x.SubjectKey)).Order());
        }
        // Administrators cannot remove a member a directory manages.
        long revision;
        await using (var db = fixture.SystemDb())
            revision = await db.TenantAccessStates.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant).Select(x => x.Revision).SingleAsync(Ct);
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new RemoveMemberRequest
            { ActorId = existing, ExpectedAccessRevision = revision }, Admin(fixture), Ct).AsTask())).Code);
        // A request for a user that cannot be applied gets 409 and changes nothing.
        var refused = await gateway.InvokeSystemAsync(new PatchScimUser
        {
            TenantId = fixture.Tenant, DirectoryId = directory.DirectoryId, CredentialHash = hash, Origin = new() { CorrelationId = Guid.NewGuid() }, UserId = taken,
            Operations = ScimUserJson.Patch(JsonNode.Parse("""{ "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"], "Operations": [{ "op": "replace", "path": "displayName", "value": "Cy" }] }"""))
        }, Ct);
        Assert.Equal((409, "uniqueness"), (refused.Problem!.Status, refused.Problem.ScimType));
        await using (var db = fixture.SystemDb())
            Assert.Null((await db.ScimDirectoryUsers.IgnoreQueryFilters().SingleAsync(x => x.UserId == taken, Ct)).DisplayName);
    }

    [Fact]
    public async Task Users_left_staged_by_a_job_that_did_not_finish_are_applied_after_the_next_change_request()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var connection = await AddConnectionAsync(fixture, Issuer);
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var directory = await gateway.InvokeAsync(new CreateScimDirectoryRequest { ConnectionId = connection }, Admin(fixture), Ct);
        var hash = ScimCredentials.Hash((await gateway.InvokeAsync(new CreateScimCredentialRequest { DirectoryId = directory.DirectoryId }, Admin(fixture), Ct)).Token)!;
        var tester = await StageAsync(gateway, fixture, directory.DirectoryId, hash, """{ "userName": "admin@acme.test", "externalId": "00u1" }""");
        var proven = await gateway.InvokeAsync(new RecordScimProofRequest { DirectoryId = directory.DirectoryId, ConnectionId = connection, Revision = 1, Subject = "00u1" },
            AccessTransport.IssuerCompletion(fixture.Authority), Ct);
        await gateway.InvokeAsync(new SetScimDirectoryStateRequest
            { DirectoryId = directory.DirectoryId, ExpectedRevision = proven.Revision, State = AccessScimState.Syncing }, Admin(fixture), Ct);
        await Eventual.UntilAsync(async () =>
        {
            await using var db = fixture.SystemDb();
            return await db.ScimDirectoryUsers.IgnoreQueryFilters().AnyAsync(x => x.UserId == tester && x.ActorId != null, Ct);
        }, "the staged user to be applied", TimeSpan.FromSeconds(30));

        // A crash between batches leaves the batches not yet committed as staged users.
        var left = new[] { Guid.CreateVersion7(), Guid.CreateVersion7() };
        await using (var db = fixture.SystemDb())
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var (user, index) in left.Select((x, i) => (x, i)))
                db.ScimDirectoryUsers.Add(new()
                {
                    TenantId = fixture.Tenant, DirectoryId = directory.DirectoryId, UserId = user, UserName = $"left{index}@acme.test", UserNameKey = $"left{index}@acme.test",
                    ExternalId = $"00u{index + 5}", Subject = $"00u{index + 5}", CreatedAt = now, UpdatedAt = now
                });
            await db.SaveChangesAsync(Ct);
        }
        var changed = await gateway.InvokeSystemAsync(new PatchScimUser
        {
            TenantId = fixture.Tenant, DirectoryId = directory.DirectoryId, CredentialHash = hash, Origin = new() { CorrelationId = Guid.NewGuid() }, UserId = tester,
            Operations = ScimUserJson.Patch(JsonNode.Parse("""{ "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"], "Operations": [{ "op": "replace", "path": "displayName", "value": "Admin" }] }"""))
        }, Ct);
        Assert.Null(changed.Problem);
        await Eventual.UntilAsync(async () =>
        {
            await using var db = fixture.SystemDb();
            return await db.ScimDirectoryUsers.IgnoreQueryFilters().CountAsync(x => left.Contains(x.UserId) && x.ActorId != null, Ct) == 2;
        }, "the users left staged to be applied", TimeSpan.FromSeconds(30));
        await using (var db = fixture.SystemDb())
        {
            // A change of an applied user renames its membership and is audited as a profile change with the directory as the source.
            var actor = (await db.ScimDirectoryUsers.IgnoreQueryFilters().SingleAsync(x => x.UserId == tester, Ct)).ActorId;
            var member = await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.ActorId == actor, Ct);
            Assert.Equal(((Guid?)directory.DirectoryId, "Admin"), (member.SourceDirectoryId, member.DisplayName));
            var renamed = await db.AuditEvents.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.Action == "scim.user.changed", Ct);
            Assert.Equal(AuditSourceKind.Directory, renamed.Source);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_staged_user_is_passed_over_until_the_persons_directory_user_elsewhere_ends(bool detach)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var connection = await AddConnectionAsync(fixture, Issuer);
        Guid elsewhere = Guid.NewGuid(), other = Guid.NewGuid(), otherUser = Guid.NewGuid();
        var otherHash = System.Security.Cryptography.SHA256.HashData(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        await using (var db = fixture.SystemDb())
        {
            // A person another syncing directory of the workspace provisions.
            db.Actors.Add(new Actor { ActorId = elsewhere });
            db.ExternalIdentities.AddRange(new ExternalIdentity { ActorId = elsewhere, Issuer = Issuer, Subject = "00u3" },
                new ExternalIdentity { ActorId = elsewhere, Issuer = IdentityFixture.Issuer, Subject = "e1" },
                // The administrator signs in through the workspace's connection, so detaching the other directory leaves one who can.
                new ExternalIdentity { ActorId = fixture.Actor, Issuer = IdentityFixture.Issuer, Subject = "admin", VerifiedAt = DateTimeOffset.UtcNow });
            var now = DateTimeOffset.UtcNow;
            db.ScimDirectories.Add(new()
            {
                TenantId = fixture.Tenant, DirectoryId = other, ConnectionId = fixture.Connection, Preset = SignInTemplate.Generic, State = ScimDirectoryState.Syncing,
                Issuer = IdentityFixture.Issuer, SubjectMapping = SignInSubjectMapping.Subject, CreatedAt = now, CreatedByActorId = fixture.Actor, ProvenAt = now,
                ProvenByActorId = fixture.Actor, ProvenIdentityRevision = 1, ProvenUserId = Guid.NewGuid()
            });
            db.ScimDirectoryCredentials.Add(new()
                { TenantId = fixture.Tenant, DirectoryId = other, CredentialId = Guid.NewGuid(), Hash = otherHash, CreatedAt = now, CreatedByActorId = fixture.Actor });
            db.ScimDirectoryUsers.Add(new()
            {
                TenantId = fixture.Tenant, DirectoryId = other, UserId = otherUser, UserName = "elsewhere", UserNameKey = "elsewhere", ExternalId = "e1",
                Subject = "e1", ActorId = elsewhere, CreatedAt = now, UpdatedAt = now
            });
            db.Memberships.Add(new() { TenantId = fixture.Tenant, ActorId = elsewhere, SourceDirectoryId = other });
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var directory = await gateway.InvokeAsync(new CreateScimDirectoryRequest { ConnectionId = connection }, Admin(fixture), Ct);
        var hash = ScimCredentials.Hash((await gateway.InvokeAsync(new CreateScimCredentialRequest { DirectoryId = directory.DirectoryId }, Admin(fixture), Ct)).Token)!;
        var ann = await StageAsync(gateway, fixture, directory.DirectoryId, hash, """{ "userName": "ann@acme.test", "externalId": "00u1" }""");
        var taken = await StageAsync(gateway, fixture, directory.DirectoryId, hash, """{ "userName": "cy@acme.test", "externalId": "00u3" }""");
        var proven = await gateway.InvokeAsync(new RecordScimProofRequest { DirectoryId = directory.DirectoryId, ConnectionId = connection, Revision = 1, Subject = "00u1" },
            AccessTransport.IssuerCompletion(fixture.Authority), Ct);
        await gateway.InvokeAsync(new SetScimDirectoryStateRequest
            { DirectoryId = directory.DirectoryId, ExpectedRevision = proven.Revision, State = AccessScimState.Syncing }, Admin(fixture), Ct);
        await Eventual.UntilAsync(async () =>
        {
            await using var db = fixture.SystemDb();
            var users = await db.ScimDirectoryUsers.IgnoreQueryFilters().Where(x => x.DirectoryId == directory.DirectoryId).ToDictionaryAsync(x => x.UserId, Ct);
            return users[ann].ActorId is not null && users[taken].RefusedRevision == users[taken].Revision;
        }, "the job to apply one user and refuse the other", TimeSpan.FromSeconds(30));
        await Eventual.UntilAsync(async () => await OutstandingJobsAsync(fixture) == 0, "the job to end", TimeSpan.FromSeconds(30));

        // A change of another user does not ask for the job again: the refused user is not due.
        var jobs = await JobsAsync(fixture);
        Assert.Null((await gateway.InvokeSystemAsync(new PatchScimUser
        {
            TenantId = fixture.Tenant, DirectoryId = directory.DirectoryId, CredentialHash = hash, Origin = new() { CorrelationId = Guid.NewGuid() }, UserId = ann,
            Operations = ScimUserJson.Patch(JsonNode.Parse("""{ "schemas": ["urn:ietf:params:scim:api:messages:2.0:PatchOp"], "Operations": [{ "op": "replace", "path": "displayName", "value": "Ann" }] }"""))
        }, Ct)).Problem);
        Assert.Equal(jobs, await JobsAsync(fixture));

        // The other directory deletes the person's user, or an administrator detaches it: the refused user is due again and the job applies it.
        if (detach)
        {
            var preview = await gateway.InvokeAsync(new GetScimDetachmentRequest { DirectoryId = other }, Admin(fixture), Ct);
            await gateway.InvokeAsync(new DetachScimDirectoryRequest { DirectoryId = other,
                ExpectedRevision = await ScimCoverageTests.DirectoryRevisionAsync(fixture, other), ExpectedAccessRevision = preview.AccessRevision }, Admin(fixture), Ct);
        }
        else
            Assert.Null((await gateway.InvokeSystemAsync(new DeleteScimUser
                { TenantId = fixture.Tenant, DirectoryId = other, CredentialHash = otherHash, Origin = new() { CorrelationId = Guid.NewGuid() }, UserId = otherUser }, Ct)).Problem);
        await Eventual.UntilAsync(async () =>
        {
            await using var db = fixture.SystemDb();
            return await db.ScimDirectoryUsers.IgnoreQueryFilters().AnyAsync(x => x.UserId == taken && x.ActorId == elsewhere && x.RefusedRevision == null, Ct);
        }, "the released user to be applied", TimeSpan.FromSeconds(30));
        await using (var db = fixture.SystemDb())
        {
            var member = await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.ActorId == elsewhere, Ct);
            Assert.Equal(((Guid?)directory.DirectoryId, (DateTimeOffset?)null), (member.SourceDirectoryId, member.RemovedAt));
        }
    }

    private static async Task<int> JobsAsync(IdentityFixture fixture)
    {
        await using var db = fixture.SystemDb();
        return await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM work.jobs WHERE definition = {ScimUserApplication.Definition.Key}")
            .SingleAsync(Ct);
    }

    private static async Task<int> OutstandingJobsAsync(IdentityFixture fixture)
    {
        await using var db = fixture.SystemDb();
        return await db.Database.SqlQuery<int>(
            $"SELECT count(*)::int AS \"Value\" FROM work.jobs WHERE definition = {ScimUserApplication.Definition.Key} AND outcome IS NULL").SingleAsync(Ct);
    }

    private static async Task<Guid> StageAsync(OperationInvoker gateway, IdentityFixture fixture, Guid directory, byte[] hash, string body)
    {
        var outcome = await gateway.InvokeSystemAsync(new CreateScimUser
        {
            TenantId = fixture.Tenant, DirectoryId = directory, CredentialHash = hash, Origin = new() { CorrelationId = Guid.NewGuid() },
            Values = ScimUserJson.Values(JsonNode.Parse(body))
        }, Ct);
        Assert.Null(outcome.Problem);
        return outcome.User!.UserId;
    }

    private static async Task<Guid> AddConnectionAsync(IdentityFixture fixture, string issuer)
    {
        await using var db = fixture.SystemDb();
        var connection = fixture.AddConnection(db, fixture.Tenant, issuer, allowed: false, name: "Okta");
        var revision = db.SignInConnectionRevisions.Local.Single(x => x.ConnectionId == connection);
        revision.Template = SignInTemplate.Okta;
        revision.SubjectMapping = SignInSubjectMapping.Subject;
        await db.SaveChangesAsync(Ct);
        return connection;
    }

    private static TrustedInvocation Admin(IdentityFixture fixture) => new(AccessTransport.TestSender(), fixture.Authority);

    private static async Task<IHost> StartAsync(IdentityFixture fixture)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway, profile: AccessTestHost.Combined);
        await host.StartAsync(Ct);
        return host;
    }
}
