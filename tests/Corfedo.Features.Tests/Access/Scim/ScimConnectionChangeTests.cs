using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Access.SignIn;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Features.Tests.Access.Scim;

/// <summary>Changes to a sign-in connection that a live directory provisions: its population stays, and a new client ID repeats the proof.</summary>
[Trait("Category", "Integration")]
public sealed class ScimConnectionChangeTests
{
    private const string Okta = "https://okta.example.test";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_linked_directory_keeps_its_connection_and_population_and_a_new_client_ID_must_reach_the_testers_provisioned_user()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var connection = await AddConnectionAsync(fixture);
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var directory = (await gateway.InvokeAsync(new CreateScimDirectoryRequest { ConnectionId = connection }, Admin(fixture), Ct)).DirectoryId;
        await using (var db = fixture.SystemDb())
        {
            // A syncing directory that provisions the administrator and the other member.
            var now = DateTimeOffset.UtcNow;
            var row = await db.ScimDirectories.IgnoreQueryFilters().SingleAsync(x => x.DirectoryId == directory, Ct);
            (row.State, row.ProvenAt, row.ProvenByActorId, row.ProvenIdentityRevision, row.ProvenUserId) =
                (ScimDirectoryState.Syncing, now, fixture.Actor, 1, Guid.NewGuid());
            ScimDirectoryUser User(Guid actor, string subject) => new()
            {
                TenantId = fixture.Tenant, DirectoryId = directory, UserId = Guid.NewGuid(), UserName = subject, UserNameKey = subject, ExternalId = subject,
                Subject = subject, ActorId = actor, CreatedAt = now, UpdatedAt = now
            };
            db.ScimDirectoryUsers.AddRange(User(fixture.Actor, "00u1"), User(fixture.OtherActor, "00u2"));
            await db.SaveChangesAsync(Ct);
        }
        var detail = await gateway.InvokeAsync(new GetSignInConnectionRequest { ConnectionId = connection }, Admin(fixture), Ct);
        var revision = detail.Connection.Revision;
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(new RemoveSignInConnectionRequest
            { ConnectionId = connection, ExpectedRevision = revision }, Admin(fixture), Ct));
        // Disabling is allowed: provisioning continues and nobody signs in through the connection.
        var disabled = await gateway.InvokeAsync(new DisableSignInConnectionRequest { ConnectionId = connection, ExpectedRevision = revision }, Admin(fixture), Ct);
        var enabled = await gateway.InvokeAsync(new ActivateSignInConnectionRequest { ConnectionId = connection, ExpectedRevision = disabled.Revision }, Admin(fixture), Ct);
        var change = new ChangeSignInConnectionRequest
        {
            ConnectionId = connection, ExpectedRevision = enabled.Revision, Name = "Okta",
            Configuration = detail.Working!.Settings with { Issuer = "https://moved.example.test" }
        };
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(change, Admin(fixture), Ct));

        // A new client ID keeps the population; its test sign-in must reach the tester's own directory user.
        await gateway.InvokeAsync(change with { Configuration = detail.Working.Settings with { ClientId = "corfedo-2" } }, Admin(fixture), Ct);
        var record = new RecordSignInTestRequest { ConnectionId = connection, CandidateRevision = 2, Subject = "00u2", Admitted = true };
        foreach (var subject in new[] { "00u2", "00u9" })
        {
            var tested = await gateway.InvokeAsync(record with { Subject = subject }, AccessTransport.IssuerCompletion(fixture.Authority), Ct);
            await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(new ActivateSignInConnectionRequest
                { ConnectionId = connection, ExpectedRevision = tested.Revision }, Admin(fixture), Ct));
        }
        var proven = await gateway.InvokeAsync(record with { Subject = "00u1" }, AccessTransport.IssuerCompletion(fixture.Authority), Ct);
        await gateway.InvokeAsync(new ActivateSignInConnectionRequest { ConnectionId = connection, ExpectedRevision = proven.Revision }, Admin(fixture), Ct);

        var read = (await gateway.InvokeAsync(new GetScimDirectoryRequest { ConnectionId = connection }, Admin(fixture), Ct)).Directory!;
        Assert.Equal((true, (Guid?)fixture.Actor), (read.ProofCurrent, read.ProvenByActorId));
        await using var check = fixture.SystemDb();
        var stored = await check.ScimDirectories.IgnoreQueryFilters().SingleAsync(x => x.DirectoryId == directory, Ct);
        var user = await check.ScimDirectoryUsers.IgnoreQueryFilters().SingleAsync(x => x.DirectoryId == directory && x.Subject == "00u1", Ct);
        Assert.Equal((2L, (Guid?)user.UserId), (stored.ProvenIdentityRevision, stored.ProvenUserId));
        Assert.Equal(2L, (await check.SignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == connection, Ct)).IdentityRevision);
        var audit = await check.AuditEvents.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.Action == "scim.directory.proven", Ct);
        Assert.Equal(directory.ToString("D"), audit.SubjectKey);
    }

    [Fact]
    public async Task A_managed_connection_with_a_directory_keeps_its_identity()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using (var db = fixture.SystemDb())
        {
            (await db.Installations.SingleAsync(Ct)).SingleTenant = true;
            await db.SaveChangesAsync(Ct);
        }
        using var encryption = new SecretEncryption("test", new Dictionary<string, byte[]> { ["test"] = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32) });
        async Task<ManagedConnectionsResult> ApplyAsync(ManagedConnectionEntry entry)
        {
            await using var db = fixture.SystemDb();
            return await ManagedConnections.ApplyAsync(db, encryption, new() { Connections = [entry] }, new Dictionary<string, byte[]> { [entry.Key] = "managed-secret"u8.ToArray() }, Ct);
        }
        var entry = new ManagedConnectionEntry { Key = "corp", Name = "Corporate", Issuer = "https://corp.example.test", ClientId = "corfedo", ClientSecretFile = "corp.secret" };
        await ApplyAsync(entry);
        Guid managed;
        await using (var db = fixture.SystemDb())
            managed = await db.SignInConnections.IgnoreQueryFilters().Where(x => x.ManagedKey == "corp").Select(x => x.ConnectionId).SingleAsync(Ct);
        using (var host = await StartAsync(fixture))
            await host.Services.GetRequiredService<OperationInvoker>().InvokeAsync(new CreateScimDirectoryRequest { ConnectionId = managed }, Admin(fixture), Ct);

        foreach (var moved in new[] { entry with { Issuer = "https://corp2.example.test" }, entry with { ClientId = "corfedo-2" } })
            Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(() => ApplyAsync(moved))).Code);
        Assert.Equal(1, (await ApplyAsync(entry with { Name = "Corp" })).Changed);
        await using var check = fixture.SystemDb();
        var row = await check.SignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == managed, Ct);
        Assert.Equal((1L, "Corp"), (row.IdentityRevision, row.Name));
    }

    private static async Task<Guid> AddConnectionAsync(IdentityFixture fixture)
    {
        await using var db = fixture.SystemDb();
        var connection = fixture.AddConnection(db, fixture.Tenant, Okta, allowed: false, name: "Okta");
        var revision = db.SignInConnectionRevisions.Local.Single(x => x.ConnectionId == connection);
        revision.Template = SignInTemplate.Okta;
        revision.SubjectMapping = SignInSubjectMapping.Subject;
        await db.SaveChangesAsync(Ct);
        return connection;
    }

    private static async Task AssertFailsAsync<T>(FailureCode code, Func<ValueTask<T>> call) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<OperationFailure>(() => call().AsTask())).Code);

    private static TrustedInvocation Admin(IdentityFixture fixture) => new(AccessTransport.TestSender(), fixture.Authority);

    private static async Task<IHost> StartAsync(IdentityFixture fixture)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway);
        await host.StartAsync(Ct);
        return host;
    }
}
