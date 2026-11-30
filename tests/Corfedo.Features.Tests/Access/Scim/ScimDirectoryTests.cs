using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Access.Scim;
using Corfedo.Features.Access.Scim.Endpoint;
using Corfedo.Features.Access.Scim.Users;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Features.Tests.Access.Scim;

[Trait("Category", "Integration")]
public sealed class ScimDirectoryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly Guid EntraTenant = Guid.Parse("8f0f43b5-2a77-4d4b-9a49-21d7b9b0c7a1");
    private static readonly string EntraIssuer = $"https://login.microsoftonline.com/{EntraTenant:D}/v2.0";

    [Fact]
    public async Task An_administrator_creates_an_Entra_directory_and_rotates_its_credential_and_members_cannot()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var connection = await AddConnectionAsync(fixture, EntraIssuer, SignInTemplate.EntraId, SignInSubjectMapping.EntraObjectId);
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var create = new CreateScimDirectoryRequest { ConnectionId = connection };
        await AssertDeniedAsync(() => gateway.InvokeAsync(create, Other(fixture), Ct));
        await AssertDeniedAsync(() => gateway.InvokeAsync(new GetScimDirectoryRequest { ConnectionId = connection }, Other(fixture), Ct));

        var created = await gateway.InvokeAsync(create, Admin(fixture), Ct);
        Assert.Equal(AccessScimState.Draft, created.State);
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(create, Admin(fixture), Ct));
        var read = (await gateway.InvokeAsync(new GetScimDirectoryRequest { ConnectionId = connection }, Admin(fixture), Ct)).Directory!;
        Assert.Equal((created.DirectoryId, AccessSignInTemplate.EntraId, AccessScimState.Draft, false, 0), (read.DirectoryId, read.Preset, read.State, read.ProofCurrent,
            read.Credentials.Count));
        await AssertDeniedAsync(() => gateway.InvokeAsync(new CreateScimCredentialRequest { DirectoryId = created.DirectoryId }, Other(fixture), Ct));

        // The token is shown once; only the SHA-256 of its 32 random bytes is stored.
        var first = await gateway.InvokeAsync(new CreateScimCredentialRequest { DirectoryId = created.DirectoryId }, Admin(fixture), Ct);
        Assert.Equal(43, first.Token.Length);
        Assert.Equal(SHA256.HashData(Base64Url.DecodeFromChars(first.Token)), ScimCredentials.Hash(first.Token));
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(new CreateScimCredentialRequest { DirectoryId = created.DirectoryId }, Admin(fixture), Ct));
        var before = DateTimeOffset.UtcNow;
        var second = await gateway.InvokeAsync(new CreateScimCredentialRequest { DirectoryId = created.DirectoryId, PreviousExpiresIn = TimeSpan.FromDays(7) },
            Admin(fixture), Ct);
        Assert.NotEqual(first.Token, second.Token);
        // At most two credentials work at a time.
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(new CreateScimCredentialRequest
            { DirectoryId = created.DirectoryId, PreviousExpiresIn = TimeSpan.FromDays(1) }, Admin(fixture), Ct));
        await AssertFailsAsync(FailureCode.InvalidArgument, () => gateway.InvokeAsync(new CreateScimCredentialRequest
            { DirectoryId = created.DirectoryId, PreviousExpiresIn = TimeSpan.FromDays(31) }, Admin(fixture), Ct));
        await AssertDeniedAsync(() => gateway.InvokeAsync(new RevokeScimCredentialRequest { DirectoryId = created.DirectoryId, CredentialId = first.CredentialId },
            Other(fixture), Ct));
        await gateway.InvokeAsync(new RevokeScimCredentialRequest { DirectoryId = created.DirectoryId, CredentialId = first.CredentialId }, Admin(fixture), Ct);

        await using var check = fixture.SystemDb();
        var stored = await check.ScimDirectoryCredentials.IgnoreQueryFilters().Where(x => x.DirectoryId == created.DirectoryId).ToDictionaryAsync(x => x.CredentialId, Ct);
        Assert.Equal(ScimCredentials.Hash(first.Token), stored[first.CredentialId].Hash);
        Assert.NotNull(stored[first.CredentialId].RevokedAt);
        Assert.InRange(stored[first.CredentialId].ExpiresAt!.Value, before.AddDays(7), DateTimeOffset.UtcNow.AddDays(7));
        Assert.Equal((null, null), (stored[second.CredentialId].ExpiresAt, stored[second.CredentialId].RevokedAt));
        read = (await gateway.InvokeAsync(new GetScimDirectoryRequest { ConnectionId = connection }, Admin(fixture), Ct)).Directory!;
        Assert.Equal([second.CredentialId, first.CredentialId], read.Credentials.Select(x => x.CredentialId));
        Assert.Equal(["scim.credential.created", "scim.credential.created", "scim.credential.revoked", "scim.directory.created"],
            (await check.AuditEvents.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant).Select(x => x.Action).ToListAsync(Ct)).Order());
    }

    [Fact]
    public async Task Connections_without_a_preset_or_on_another_directory_population_are_refused()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var sub = await AddConnectionAsync(fixture, EntraIssuer, SignInTemplate.EntraId, SignInSubjectMapping.Subject);
        var common = await AddConnectionAsync(fixture, "https://login.microsoftonline.com/common/v2.0", SignInTemplate.EntraId, SignInSubjectMapping.EntraObjectId);
        var google = await AddConnectionAsync(fixture, "https://accounts.google.com", SignInTemplate.GoogleWorkspace, SignInSubjectMapping.Subject);
        var okta = await AddConnectionAsync(fixture, "https://okta.example.test", SignInTemplate.Okta, SignInSubjectMapping.Subject);
        var sameOkta = await AddConnectionAsync(fixture, "https://okta.example.test", SignInTemplate.Okta, SignInSubjectMapping.Subject);
        var authentik = await AddConnectionAsync(fixture, "https://authentik.example.test/application/o/corfedo/", SignInTemplate.Authentik,
            SignInSubjectMapping.Subject);
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        foreach (var refused in new[] { sub, common, google })
            await AssertFailsAsync(FailureCode.InvalidArgument, () => gateway.InvokeAsync(new CreateScimDirectoryRequest { ConnectionId = refused }, Admin(fixture), Ct));
        var created = await gateway.InvokeAsync(new CreateScimDirectoryRequest { ConnectionId = okta }, Admin(fixture), Ct);
        Assert.Equal(AccessScimState.Draft, created.State);
        // A second connection with the same issuer and identity key has the same population.
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(new CreateScimDirectoryRequest { ConnectionId = sameOkta }, Admin(fixture), Ct));
        // The generic fixture connection has a preset too.
        await gateway.InvokeAsync(new CreateScimDirectoryRequest { ConnectionId = fixture.Connection }, Admin(fixture), Ct);
        // Authentik sends the user's hashed ID, its default OIDC sub, as externalId.
        var authentikDirectory = await gateway.InvokeAsync(new CreateScimDirectoryRequest { ConnectionId = authentik }, Admin(fixture), Ct);
        Assert.Equal(AccessSignInTemplate.Authentik,
            (await gateway.InvokeAsync(new GetScimDirectoryRequest { ConnectionId = authentik }, Admin(fixture), Ct)).Directory!.Preset);
        await using var db = fixture.SystemDb();
        var directory = await db.ScimDirectories.IgnoreQueryFilters().SingleAsync(x => x.DirectoryId == authentikDirectory.DirectoryId, Ct);
        var hashedId = Convert.ToHexStringLower(SHA256.HashData("7f1d2c4e-authentik-user"u8));
        Assert.Equal(hashedId, ScimPresets.Subject(directory, hashedId));
    }

    [Fact]
    public async Task A_proof_sign_in_must_reach_a_provisioned_user_before_the_directory_starts_syncing()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var connection = await AddConnectionAsync(fixture, EntraIssuer, SignInTemplate.EntraId, SignInSubjectMapping.EntraObjectId);
        // Every role, so the directory's users can be staged through the SCIM operations.
        using var host = await StartAsync(fixture, AccessTestHost.Combined);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var created = await gateway.InvokeAsync(new CreateScimDirectoryRequest { ConnectionId = connection }, Admin(fixture), Ct);
        var objectId = Guid.NewGuid();
        await using (var db = fixture.SystemDb())
        {
            var directory = await db.ScimDirectories.IgnoreQueryFilters().SingleAsync(x => x.DirectoryId == created.DirectoryId, Ct);
            Assert.Equal($"{EntraTenant:D}/{objectId:D}", ScimPresets.Subject(directory, objectId.ToString("N")));
            Assert.Null(ScimPresets.Subject(directory, "not-an-object-id"));
        }
        // The person is staged as the endpoint stages an Entra ID request: the parsed body through the directory's create operation.
        var credential = await gateway.InvokeAsync(new CreateScimCredentialRequest { DirectoryId = created.DirectoryId }, Admin(fixture), Ct);
        var staged = await gateway.InvokeSystemAsync(new CreateScimUser
        {
            TenantId = fixture.Tenant, DirectoryId = created.DirectoryId, CredentialHash = ScimCredentials.Hash(credential.Token)!, Origin = new() { CorrelationId = Guid.NewGuid() },
            Values = ScimUserJson.Values(JsonNode.Parse($$"""{ "externalId": "{{objectId:D}}", "userName": "admin@contoso.test", "active": true }"""))
        }, Ct);
        Assert.Null(staged.Problem);
        var start = await gateway.InvokeAsync(new StartScimProofRequest { DirectoryId = created.DirectoryId }, Admin(fixture), Ct);
        Assert.Equal((connection, 1L), (start.ConnectionId, start.WorkingRevision));
        await AssertDeniedAsync(() => gateway.InvokeAsync(new StartScimProofRequest { DirectoryId = created.DirectoryId }, Other(fixture), Ct));
        var current = (await gateway.InvokeAsync(new GetScimDirectoryRequest { ConnectionId = connection }, Admin(fixture), Ct)).Directory!.Revision;
        var sync = new SetScimDirectoryStateRequest { DirectoryId = created.DirectoryId, ExpectedRevision = current, State = AccessScimState.Syncing };
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(sync, Admin(fixture), Ct));

        // A sign-in that reaches no provisioned user is recorded and proves nothing.
        var record = new RecordScimProofRequest { DirectoryId = created.DirectoryId, ConnectionId = connection, Revision = 1, Subject = $"{EntraTenant:D}/{Guid.NewGuid():D}" };
        var refused = await gateway.InvokeAsync(record, AccessTransport.IssuerCompletion(fixture.Authority), Ct);
        Assert.False(refused.Matched);
        var read = (await gateway.InvokeAsync(new GetScimDirectoryRequest { ConnectionId = connection }, Admin(fixture), Ct)).Directory!;
        Assert.Equal((false, false, (DateTimeOffset?)null), (read.LastProof!.Matched, read.ProofCurrent, read.ProvenAt));
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(sync with { ExpectedRevision = refused.Revision }, Admin(fixture), Ct));
        // A sign-in through another revision than the working one is refused.
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(record with { Revision = 2 }, AccessTransport.IssuerCompletion(fixture.Authority), Ct));

        var proven = await gateway.InvokeAsync(record with { Subject = $"{EntraTenant:D}/{objectId:D}" }, AccessTransport.IssuerCompletion(fixture.Authority), Ct);
        Assert.True(proven.Matched);
        read = (await gateway.InvokeAsync(new GetScimDirectoryRequest { ConnectionId = connection }, Admin(fixture), Ct)).Directory!;
        Assert.Equal((true, true, fixture.Actor, 1), (read.LastProof!.Matched, read.ProofCurrent, read.ProvenByActorId, read.StagedUsers));
        await AssertFailsAsync(FailureCode.RevisionChanged, () => gateway.InvokeAsync(sync, Admin(fixture), Ct));
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(sync with { ExpectedRevision = proven.Revision, State = AccessScimState.Required, ExpectedAccessRevision = 1 },
            Admin(fixture), Ct));
        await AssertDeniedAsync(() => gateway.InvokeAsync(sync with { ExpectedRevision = proven.Revision }, Other(fixture), Ct));
        var syncing = await gateway.InvokeAsync(sync with { ExpectedRevision = proven.Revision }, Admin(fixture), Ct);
        Assert.Equal(AccessScimState.Syncing, syncing.State);

        await using var check = fixture.SystemDb();
        Assert.Equal(["scim.credential.created", "scim.directory.created", "scim.directory.proven", "scim.directory.state_changed"],
            (await check.AuditEvents.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant).Select(x => x.Action).ToListAsync(Ct)).Order());
    }

    [Fact]
    public async Task A_proof_made_before_a_connection_identity_change_does_not_let_the_directory_start_syncing()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var connection = await AddConnectionAsync(fixture, "https://okta.example.test", SignInTemplate.Okta, SignInSubjectMapping.Subject);
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var created = await gateway.InvokeAsync(new CreateScimDirectoryRequest { ConnectionId = connection }, Admin(fixture), Ct);
        await using (var db = fixture.SystemDb())
        {
            db.ScimDirectoryUsers.Add(new()
            {
                TenantId = fixture.Tenant, DirectoryId = created.DirectoryId, UserId = Guid.NewGuid(), UserName = "admin", UserNameKey = "admin", ExternalId = "00u1", Subject = "00u1",
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(Ct);
        }
        var proven = await gateway.InvokeAsync(new RecordScimProofRequest { DirectoryId = created.DirectoryId, ConnectionId = connection, Revision = 1, Subject = "00u1" },
            AccessTransport.IssuerCompletion(fixture.Authority), Ct);
        await using (var db = fixture.SystemDb())
        {
            (await db.SignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == connection, Ct)).IdentityRevision++;
            await db.SaveChangesAsync(Ct);
        }
        Assert.False((await gateway.InvokeAsync(new GetScimDirectoryRequest { ConnectionId = connection }, Admin(fixture), Ct)).Directory!.ProofCurrent);
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(new SetScimDirectoryStateRequest
            { DirectoryId = created.DirectoryId, ExpectedRevision = proven.Revision, State = AccessScimState.Syncing }, Admin(fixture), Ct));
    }

    private static async Task<Guid> AddConnectionAsync(IdentityFixture fixture, string issuer, SignInTemplate template, SignInSubjectMapping mapping)
    {
        await using var db = fixture.SystemDb();
        var connection = fixture.AddConnection(db, fixture.Tenant, issuer, allowed: false, name: template.ToString());
        var revision = db.SignInConnectionRevisions.Local.Single(x => x.ConnectionId == connection);
        revision.Template = template;
        revision.SubjectMapping = mapping;
        await db.SaveChangesAsync(Ct);
        return connection;
    }

    private static async Task AssertDeniedAsync<T>(Func<ValueTask<T>> call) =>
        Assert.Contains((await Assert.ThrowsAsync<OperationFailure>(() => call().AsTask())).Code, new[] { FailureCode.PermissionDenied, FailureCode.NotFound });

    private static async Task AssertFailsAsync<T>(FailureCode code, Func<ValueTask<T>> call) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<OperationFailure>(() => call().AsTask())).Code);

    private static TrustedInvocation Admin(IdentityFixture fixture) => Trusted(fixture.Authority);

    private static TrustedInvocation Other(IdentityFixture fixture) =>
        Trusted(fixture.Authority with { ActorId = fixture.OtherActor, ContinuityId = Guid.NewGuid() });

    private static TrustedInvocation Trusted(InvocationAuthority caller) => new(AccessTransport.TestSender(), caller);

    private static async Task<IHost> StartAsync(IdentityFixture fixture, string profile = AccessTestHost.Gateway)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway, profile: profile);
        await host.StartAsync(Ct);
        return host;
    }
}
