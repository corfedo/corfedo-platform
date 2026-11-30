using System.Text.Json.Nodes;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Access.Scim;
using Corfedo.Features.Access.Scim.Endpoint;
using Corfedo.Features.Access.Scim.Users;
using Corfedo.Runtime.Authorization;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Features.Tests.Access.Scim;

/// <summary>
/// A directory's Required state: the covered members without a directory user it keeps out, the confirmation of that list, the administrator
/// safeguard and admission, in a host composed of every role.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ScimCoverageTests
{
    private const string Okta = "https://okta.example.test";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Required_keeps_out_covered_members_without_a_directory_user_until_they_are_provisioned_or_the_directory_syncs_again()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var connection = await AddConnectionAsync(fixture, Okta, SignInTemplate.Okta);
        Guid kept = Guid.NewGuid(), returning = Guid.NewGuid(), newcomer = Guid.NewGuid(), session = Guid.NewGuid();
        await using (var db = fixture.SystemDb())
        {
            // The administrator signs in through the fixture's connection, outside the directory's population; the other member has no
            // identity in it either.
            db.ExternalIdentities.Add(new() { ActorId = fixture.Actor, Issuer = IdentityFixture.Issuer, Subject = "admin", VerifiedAt = DateTimeOffset.UtcNow });
            db.Actors.AddRange(new Actor { ActorId = kept }, new Actor { ActorId = returning }, new Actor { ActorId = newcomer });
            db.ExternalIdentities.AddRange(new ExternalIdentity { ActorId = kept, Issuer = Okta, Subject = "00u9" },
                new ExternalIdentity { ActorId = returning, Issuer = Okta, Subject = "00u8" }, new ExternalIdentity { ActorId = newcomer, Issuer = Okta, Subject = "00u7" });
            db.Memberships.AddRange(new TenantMembership { TenantId = fixture.Tenant, ActorId = kept, DisplayName = "Kim" },
                new TenantMembership { TenantId = fixture.Tenant, ActorId = returning, DisplayName = "Ray" });
            db.AuthenticationSessions.Add(new()
            {
                SessionId = session, ActorId = kept, ConnectionId = fixture.Connection, TenantId = fixture.Tenant, ActorSecurityRevision = 1, IdentityRevision = 1,
                CredentialRevision = 1, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
            });
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var (directory, hash) = await SyncingAsync(gateway, fixture, connection, """{ "userName": "tester@acme.test", "externalId": "00u1" }""", "00u1");

        var coverage = await gateway.InvokeAsync(new GetScimCoverageRequest { DirectoryId = directory }, Admin(fixture), Ct);
        Assert.Equal([(kept, "Kim", false), (returning, "Ray", false)], coverage.Members.Select(x => (x.ActorId, x.DisplayName, x.Administrator)));
        await AssertDeniedAsync(() => gateway.InvokeAsync(new GetScimCoverageRequest { DirectoryId = directory }, Other(fixture), Ct));
        var revision = await DirectoryRevisionAsync(fixture, directory);
        var require = new SetScimDirectoryStateRequest
            { DirectoryId = directory, ExpectedRevision = revision, State = AccessScimState.Required, ExpectedAccessRevision = coverage.AccessRevision - 1 };
        // The confirmation holds only at the access revision the list was read at.
        await AssertFailsAsync(FailureCode.RevisionChanged, () => gateway.InvokeAsync(require, Admin(fixture), Ct));
        await AssertFailsAsync(FailureCode.InvalidArgument, () => gateway.InvokeAsync(require with { ExpectedAccessRevision = null }, Admin(fixture), Ct));
        var required = await gateway.InvokeAsync(require with { ExpectedAccessRevision = coverage.AccessRevision }, Admin(fixture), Ct);
        Assert.Equal((AccessScimState.Required, coverage.AccessRevision + 2), (required.State, required.AccessRevision));

        await using (var db = fixture.SystemDb())
        {
            var members = await db.Memberships.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant).ToDictionaryAsync(x => x.ActorId, Ct);
            // Not suspended and not removed: their credentials are revoked and their revisions advanced.
            Assert.Equal((MembershipState.Active, (DateTimeOffset?)null, 2L), (members[kept].State, members[kept].RemovedAt, members[kept].CredentialRevision));
            Assert.Equal(2L, members[returning].CredentialRevision);
            Assert.Equal(1L, members[fixture.OtherActor].CredentialRevision);
            Assert.NotNull((await db.AuthenticationSessions.IgnoreQueryFilters().SingleAsync(x => x.SessionId == session, Ct)).RevokedAt);
            var revoked = await db.AuditEvents.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.Action == "session.revoked", Ct);
            Assert.Contains("directory_not_provisioned", revoked.Detail);
        }
        Assert.Equal(new[] { fixture.Actor, fixture.OtherActor, TesterActor(fixture, directory) }.Order(), await EffectiveMembersAsync(fixture));
        // Admission neither restores a covered member nor admits a covered newcomer while the directory requires provisioning.
        Assert.Equal(AccessAdmission.NotProvisioned, (await AdmitAsync(gateway, fixture, kept)).Admission);
        Assert.Equal(AccessAdmission.NotProvisioned, (await AdmitAsync(gateway, fixture, newcomer)).Admission);
        await using (var db = fixture.SystemDb())
            Assert.False(await db.Memberships.IgnoreQueryFilters().AnyAsync(x => x.TenantId == fixture.Tenant && x.ActorId == newcomer, Ct));

        // Provisioning lets the member in again with a fresh sign-in: the revoked session stays revoked and the revision advances again.
        var provisioned = await gateway.InvokeSystemAsync(new CreateScimUser
        {
            TenantId = fixture.Tenant, DirectoryId = directory, CredentialHash = hash, Origin = new() { CorrelationId = Guid.NewGuid() },
            Values = ScimUserJson.Values(JsonNode.Parse("""{ "userName": "kim@acme.test", "externalId": "00u9" }"""))
        }, Ct);
        Assert.Null(provisioned.Problem);
        Assert.Contains(kept, await EffectiveMembersAsync(fixture));
        Assert.Equal(3L, await CredentialRevisionAsync(fixture, kept));
        Assert.Equal([returning], (await gateway.InvokeAsync(new GetScimCoverageRequest { DirectoryId = directory }, Admin(fixture), Ct)).Members.Select(x => x.ActorId));

        // Returning to Syncing lets the remaining member in with a fresh sign-in and admits newcomers again; the safeguard does not apply.
        var syncing = await gateway.InvokeAsync(new SetScimDirectoryStateRequest
            { DirectoryId = directory, ExpectedRevision = required.Revision, State = AccessScimState.Syncing }, Admin(fixture), Ct);
        Assert.Equal((AccessScimState.Syncing, required.AccessRevision + 2), (syncing.State, syncing.AccessRevision));
        Assert.Equal(3L, await CredentialRevisionAsync(fixture, returning));
        Assert.Contains(returning, await EffectiveMembersAsync(fixture));
        Assert.Equal(AccessAdmission.Admitted, (await AdmitAsync(gateway, fixture, newcomer)).Admission);
        await using (var db = fixture.SystemDb())
            Assert.Equal(["required", "syncing"], (await db.AuditEvents.IgnoreQueryFilters()
                .Where(x => x.TenantId == fixture.Tenant && x.Action == "scim.directory.state_changed").OrderBy(x => x.CreatedAt).Select(x => x.Detail!).ToListAsync(Ct))
                .Skip(1).Select(x => JsonNode.Parse(x)!["to"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Required_is_refused_while_it_would_keep_out_every_administrator()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using (var db = fixture.SystemDb())
        {
            db.ExternalIdentities.Add(new() { ActorId = fixture.Actor, Issuer = IdentityFixture.Issuer, Subject = "admin", VerifiedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        // The directory provisions the people of the connection the administrator signs in through, and does not provision the administrator.
        var (directory, hash) = await SyncingAsync(gateway, fixture, fixture.Connection, """{ "userName": "tester@acme.test", "externalId": "tester" }""", "tester");
        var coverage = await gateway.InvokeAsync(new GetScimCoverageRequest { DirectoryId = directory }, Admin(fixture), Ct);
        Assert.Equal([(fixture.Actor, true)], coverage.Members.Select(x => (x.ActorId, x.Administrator)));
        var revision = await DirectoryRevisionAsync(fixture, directory);
        var require = new SetScimDirectoryStateRequest
            { DirectoryId = directory, ExpectedRevision = revision, State = AccessScimState.Required, ExpectedAccessRevision = coverage.AccessRevision };
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(require, Admin(fixture), Ct));
        await using (var db = fixture.SystemDb())
        {
            Assert.Equal(ScimDirectoryState.Syncing, (await db.ScimDirectories.IgnoreQueryFilters().SingleAsync(x => x.DirectoryId == directory, Ct)).State);
            Assert.Null((await db.AuthenticationSessions.IgnoreQueryFilters().SingleAsync(x => x.SessionId == fixture.Session, Ct)).RevokedAt);
            Assert.Equal(1L, await CredentialRevisionAsync(fixture, fixture.Actor));
        }
        // Once the directory provisions the administrator, Required keeps nobody out.
        var provisioned = await gateway.InvokeSystemAsync(new CreateScimUser
        {
            TenantId = fixture.Tenant, DirectoryId = directory, CredentialHash = hash, Origin = new() { CorrelationId = Guid.NewGuid() },
            Values = ScimUserJson.Values(JsonNode.Parse("""{ "userName": "admin@acme.test", "externalId": "admin" }"""))
        }, Ct);
        Assert.Null(provisioned.Problem);
        coverage = await gateway.InvokeAsync(new GetScimCoverageRequest { DirectoryId = directory }, Admin(fixture), Ct);
        Assert.Empty(coverage.Members);
        var required = await gateway.InvokeAsync(require with { ExpectedAccessRevision = coverage.AccessRevision }, Admin(fixture), Ct);
        Assert.Equal((AccessScimState.Required, coverage.AccessRevision), (required.State, required.AccessRevision));
    }

    internal static Guid TesterActor(IdentityFixture fixture, Guid directory)
    {
        using var db = fixture.SystemDb();
        return db.ScimDirectoryUsers.IgnoreQueryFilters().Where(x => x.DirectoryId == directory && x.ActorId != null).Select(x => x.ActorId!.Value).Single();
    }

    /// <summary>A directory on the connection with a credential and one proven user, syncing once that user is applied.</summary>
    internal static async Task<(Guid Directory, byte[] Hash)> SyncingAsync(OperationInvoker gateway, IdentityFixture fixture, Guid connection, string tester, string subject)
    {
        var directory = await gateway.InvokeAsync(new CreateScimDirectoryRequest { ConnectionId = connection }, Admin(fixture), Ct);
        var hash = ScimCredentials.Hash((await gateway.InvokeAsync(new CreateScimCredentialRequest { DirectoryId = directory.DirectoryId }, Admin(fixture), Ct)).Token)!;
        var staged = await gateway.InvokeSystemAsync(new CreateScimUser
        {
            TenantId = fixture.Tenant, DirectoryId = directory.DirectoryId, CredentialHash = hash, Origin = new() { CorrelationId = Guid.NewGuid() },
            Values = ScimUserJson.Values(JsonNode.Parse(tester))
        }, Ct);
        Assert.Null(staged.Problem);
        var proven = await gateway.InvokeAsync(new RecordScimProofRequest { DirectoryId = directory.DirectoryId, ConnectionId = connection, Revision = 1, Subject = subject },
            AccessTransport.IssuerCompletion(fixture.Authority), Ct);
        Assert.True(proven.Matched);
        await gateway.InvokeAsync(new SetScimDirectoryStateRequest
            { DirectoryId = directory.DirectoryId, ExpectedRevision = proven.Revision, State = AccessScimState.Syncing }, Admin(fixture), Ct);
        await Eventual.UntilAsync(async () =>
        {
            await using var db = fixture.SystemDb();
            return await db.ScimDirectoryUsers.IgnoreQueryFilters().AnyAsync(x => x.UserId == staged.User!.UserId && x.ActorId != null, Ct);
        }, "the staged user to be applied", TimeSpan.FromSeconds(30));
        return (directory.DirectoryId, hash);
    }

    internal static async Task<long> DirectoryRevisionAsync(IdentityFixture fixture, Guid directory)
    {
        await using var db = fixture.SystemDb();
        return await db.ScimDirectories.IgnoreQueryFilters().Where(x => x.DirectoryId == directory).Select(x => x.Revision).SingleAsync(Ct);
    }

    internal static async Task<long> CredentialRevisionAsync(IdentityFixture fixture, Guid actor)
    {
        await using var db = fixture.SystemDb();
        return await db.Memberships.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant && x.ActorId == actor).Select(x => x.CredentialRevision).SingleAsync(Ct);
    }

    internal static async Task<Guid[]> EffectiveMembersAsync(IdentityFixture fixture)
    {
        await using var db = fixture.TenantDb();
        return (await ProductAccessQueries.Members(db, fixture.Tenant).Select(x => x.ActorId).ToListAsync(Ct)).Order().ToArray();
    }

    internal static async Task<AdmitMembershipResponse> AdmitAsync(OperationInvoker gateway, IdentityFixture fixture, Guid actor)
    {
        var session = Guid.NewGuid();
        await using (var db = fixture.SystemDb())
        {
            var revision = await db.Memberships.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant && x.ActorId == actor)
                .Select(x => (long?)x.CredentialRevision).SingleOrDefaultAsync(Ct);
            db.AuthenticationSessions.Add(new()
            {
                SessionId = session, ActorId = actor, ConnectionId = fixture.Connection, TenantId = fixture.Tenant, ActorSecurityRevision = 1, IdentityRevision = 1,
                CredentialRevision = revision, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1), AdmissionClaims = []
            });
            await db.SaveChangesAsync(Ct);
        }
        var caller = fixture.Authority with { ActorId = actor, ContinuityId = session, Provenance = fixture.Authority.Provenance with { CredentialReference = session } };
        return await gateway.InvokeAsync(new AdmitMembershipRequest(), AccessTransport.IssuerCompletion(caller), Ct);
    }

    internal static async Task<Guid> AddConnectionAsync(IdentityFixture fixture, string issuer, SignInTemplate template)
    {
        await using var db = fixture.SystemDb();
        var connection = fixture.AddConnection(db, fixture.Tenant, issuer, allowed: false, name: template.ToString());
        var revision = db.SignInConnectionRevisions.Local.Single(x => x.ConnectionId == connection);
        revision.Template = template;
        revision.SubjectMapping = SignInSubjectMapping.Subject;
        await db.SaveChangesAsync(Ct);
        return connection;
    }

    private static async Task AssertDeniedAsync<T>(Func<ValueTask<T>> call) =>
        Assert.Contains((await Assert.ThrowsAsync<OperationFailure>(() => call().AsTask())).Code, new[] { FailureCode.PermissionDenied, FailureCode.NotFound });

    internal static async Task AssertFailsAsync<T>(FailureCode code, Func<ValueTask<T>> call) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<OperationFailure>(() => call().AsTask())).Code);

    internal static TrustedInvocation Admin(IdentityFixture fixture) => new(AccessTransport.TestSender(), fixture.Authority);

    private static TrustedInvocation Other(IdentityFixture fixture) =>
        new(AccessTransport.TestSender(), fixture.Authority with { ActorId = fixture.OtherActor, ContinuityId = Guid.NewGuid() });

    internal static async Task<IHost> StartAsync(IdentityFixture fixture)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway, profile: AccessTestHost.Combined);
        await host.StartAsync(Ct);
        return host;
    }
}
