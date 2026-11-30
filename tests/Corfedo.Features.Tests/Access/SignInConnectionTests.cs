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
using ChangeKind = Corfedo.Data.Entities.System.ChangeKind;

namespace Corfedo.Features.Tests.Access;

[Trait("Category", "Integration")]
public sealed class SignInConnectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly SignInConfigurationInput Okta = new()
    {
        Issuer = "https://okta.example.test", ClientId = "corfedo", Template = AccessSignInTemplate.Okta, SubjectMapping = AccessSubjectMapping.Subject,
        Conditions = [new() { Claim = "groups", Kind = AccessConditionKind.Contains, Value = "engineering" }]
    };

    [Fact]
    public async Task An_administrator_creates_tests_activates_and_prefers_a_connection_and_members_cannot()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using (var db = fixture.SystemDb())
        {
            db.ExternalIdentities.Add(new() { ActorId = fixture.Actor, Issuer = IdentityFixture.Issuer, Subject = "admin", VerifiedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var create = new CreateSignInConnectionRequest { Name = "Okta", Configuration = Okta, ClientSecret = "okta-secret" };
        await AssertDeniedAsync(() => gateway.InvokeAsync(create, Other(fixture), Ct));
        await AssertDeniedAsync(() => gateway.InvokeAsync(new ListSignInConnectionsRequest(), Other(fixture), Ct));
        // Only the Entra ID template keys identities by object ID.
        await AssertFailsAsync(FailureCode.InvalidArgument, () => gateway.InvokeAsync(create with
            { Configuration = Okta with { SubjectMapping = AccessSubjectMapping.EntraObjectId } }, Admin(fixture), Ct));

        var created = await gateway.InvokeAsync(create, Admin(fixture), Ct);
        Assert.Equal(AccessSignInState.Draft, created.State);
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(new ActivateSignInConnectionRequest
            { ConnectionId = created.ConnectionId, ExpectedRevision = created.Revision }, Admin(fixture), Ct));
        var test = await gateway.InvokeAsync(new StartSignInTestRequest { ConnectionId = created.ConnectionId }, Admin(fixture), Ct);
        Assert.Equal(1, test.CandidateRevision);
        var tested = await gateway.InvokeAsync(new RecordSignInTestRequest { ConnectionId = created.ConnectionId, CandidateRevision = 1, Subject = "okta-subject",
            Email = "dev@example.test", Admitted = true }, AccessTransport.IssuerCompletion(fixture.Authority), Ct);
        Assert.Equal(AccessSignInState.Tested, tested.State);
        var detail = await gateway.InvokeAsync(new GetSignInConnectionRequest { ConnectionId = created.ConnectionId }, Admin(fixture), Ct);
        Assert.Null(detail.Working);
        Assert.Equal("engineering", Assert.Single(detail.Candidate!.Settings.Conditions).Value);
        Assert.Equal(("okta-subject", true, false, (Guid?)null), (detail.LastTest!.Subject, detail.LastTest.Admitted, detail.LastTest.KeepsAdministrator, detail.LastTest.ActorId));

        var activated = await gateway.InvokeAsync(new ActivateSignInConnectionRequest { ConnectionId = created.ConnectionId, ExpectedRevision = tested.Revision },
            Admin(fixture), Ct);
        Assert.Equal(AccessSignInState.Enabled, activated.State);
        var list = await gateway.InvokeAsync(new ListSignInConnectionsRequest(), Admin(fixture), Ct);
        await AssertFailsAsync(FailureCode.RevisionChanged, () => gateway.InvokeAsync(new SetAllowedSignInConnectionsRequest
            { Allowed = [fixture.Connection, created.ConnectionId], Preferred = created.ConnectionId, ExpectedAccessRevision = list.AccessRevision + 1 }, Admin(fixture), Ct));
        var allowed = await gateway.InvokeAsync(new SetAllowedSignInConnectionsRequest
            { Allowed = [fixture.Connection, created.ConnectionId], Preferred = created.ConnectionId, ExpectedAccessRevision = list.AccessRevision }, Admin(fixture), Ct);
        Assert.Equal(list.AccessRevision + 1, allowed.AccessRevision);
        var summary = (await gateway.InvokeAsync(new ListSignInConnectionsRequest(), Admin(fixture), Ct)).Connections.Single(x => x.ConnectionId == created.ConnectionId);
        Assert.Equal((AccessSignInState.Enabled, true, true, false, "https://okta.example.test"), (summary.State, summary.Allowed, summary.Preferred, summary.HasCandidate, summary.Issuer));

        await using var check = fixture.SystemDb();
        Assert.Equal(["sign_in.connection.activated", "sign_in.connection.created", "sign_in.connection.tested", "tenant.sign_in.allowed_changed"],
            (await check.AuditEvents.IgnoreQueryFilters().Where(x => x.TenantId == fixture.Tenant).Select(x => x.Action).ToListAsync(Ct)).Order());
        Assert.True(await check.ChangeFeed.AnyAsync(x => x.Kind == ChangeKind.ConnectionConfiguration && x.Key == created.ConnectionId.ToString("D"), Ct));
        Assert.True(await check.ChangeFeed.AnyAsync(x => x.Kind == ChangeKind.TenantAccess && x.TenantId == fixture.Tenant && x.Revision == allowed.AccessRevision, Ct));
    }

    [Fact]
    public async Task Changes_that_would_lock_out_every_administrator_are_refused_and_a_tested_migration_advances_the_identity_revision()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using (var db = fixture.SystemDb())
        {
            db.ExternalIdentities.Add(new() { ActorId = fixture.Actor, Issuer = IdentityFixture.Issuer, Subject = "admin", VerifiedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var list = await gateway.InvokeAsync(new ListSignInConnectionsRequest(), Admin(fixture), Ct);
        var current = list.Connections.Single(x => x.ConnectionId == fixture.Connection);
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(new DisableSignInConnectionRequest
            { ConnectionId = fixture.Connection, ExpectedRevision = current.Revision }, Admin(fixture), Ct));
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(new SetAllowedSignInConnectionsRequest
            { Allowed = [], ExpectedAccessRevision = list.AccessRevision }, Admin(fixture), Ct));

        // Moving the connection to another issuer is an identity migration; only the tester's verified result counts.
        var detail = await gateway.InvokeAsync(new GetSignInConnectionRequest { ConnectionId = fixture.Connection }, Admin(fixture), Ct);
        var changed = await gateway.InvokeAsync(new ChangeSignInConnectionRequest { ConnectionId = fixture.Connection, ExpectedRevision = current.Revision,
            Name = "Moved", Configuration = detail.Working!.Settings with { Issuer = "https://moved.example.test" } }, Admin(fixture), Ct);
        Assert.True((await gateway.InvokeAsync(new GetSignInConnectionRequest { ConnectionId = fixture.Connection }, Admin(fixture), Ct)).IdentityMigration);
        var record = new RecordSignInTestRequest { ConnectionId = fixture.Connection, CandidateRevision = 2, Subject = "admin", Admitted = true };
        var tested = await gateway.InvokeAsync(record, AccessTransport.IssuerCompletion(fixture.Authority), Ct);
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(new ActivateSignInConnectionRequest
            { ConnectionId = fixture.Connection, ExpectedRevision = tested.Revision }, Admin(fixture), Ct));
        // The administrator links an identity on the new issuer before activation.
        await using (var db = fixture.SystemDb())
        {
            db.ExternalIdentities.Add(new() { ActorId = fixture.Actor, Issuer = "https://moved.example.test", Subject = "admin", VerifiedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        tested = await gateway.InvokeAsync(record, AccessTransport.IssuerCompletion(fixture.Authority), Ct);
        Assert.True((await gateway.InvokeAsync(new GetSignInConnectionRequest { ConnectionId = fixture.Connection }, Admin(fixture), Ct)).LastTest!.ResolvedToTester);
        var activated = await gateway.InvokeAsync(new ActivateSignInConnectionRequest { ConnectionId = fixture.Connection, ExpectedRevision = tested.Revision },
            Admin(fixture), Ct);
        // A secret rotation keeps the identity revision, so sessions survive it.
        var rotated = await gateway.InvokeAsync(new RotateSignInSecretRequest { ConnectionId = fixture.Connection, ExpectedRevision = activated.Revision,
            ClientSecret = "rotated" }, Admin(fixture), Ct);
        Assert.Equal(activated.Revision + 1, rotated.Revision);
        await using var check = fixture.SystemDb();
        var connection = await check.SignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == fixture.Connection, Ct);
        Assert.Equal((2L, (long?)2, (long?)null, "Moved"), (connection.IdentityRevision, connection.WorkingRevision, connection.CandidateRevision, connection.Name));
        // Only the working revision and its current secret remain.
        var revision = await check.SignInConnectionRevisions.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == fixture.Connection, Ct);
        Assert.Equal("https://moved.example.test", revision.Issuer);
        Assert.Equal(changed.Revision + 4, rotated.Revision);
        Assert.Single(await check.SignInSecrets.IgnoreQueryFilters().Where(x => x.SecretId == revision.SecretId).ToListAsync(Ct));
        Assert.Equal(2, await check.SignInSecrets.IgnoreQueryFilters().CountAsync(x => x.TenantId == fixture.Tenant, Ct));
    }

    [Fact]
    public async Task A_tested_migration_keeps_an_administrator_only_while_the_tested_administrator_has_product_access()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using (var db = fixture.SystemDb())
        {
            (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant && x.ActorId == fixture.OtherActor, Ct)).Role =
                MembershipRole.Administrator;
            db.ExternalIdentities.Add(new() { ActorId = fixture.OtherActor, Issuer = "https://moved.example.test", Subject = "other", VerifiedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var current = (await gateway.InvokeAsync(new ListSignInConnectionsRequest(), Admin(fixture), Ct)).Connections.Single(x => x.ConnectionId == fixture.Connection);
        var detail = await gateway.InvokeAsync(new GetSignInConnectionRequest { ConnectionId = fixture.Connection }, Admin(fixture), Ct);
        await gateway.InvokeAsync(new ChangeSignInConnectionRequest { ConnectionId = fixture.Connection, ExpectedRevision = current.Revision,
            Name = "Moved", Configuration = detail.Working!.Settings with { Issuer = "https://moved.example.test" } }, Admin(fixture), Ct);
        var tested = await gateway.InvokeAsync(new RecordSignInTestRequest { ConnectionId = fixture.Connection, CandidateRevision = 2, Subject = "other",
            Admitted = true }, AccessTransport.IssuerCompletion(fixture.Authority), Ct);
        Assert.True((await gateway.InvokeAsync(new GetSignInConnectionRequest { ConnectionId = fixture.Connection }, Admin(fixture), Ct)).LastTest!.KeepsAdministrator);

        // The tested administrator's account is disabled after the test: the shortcut no longer keeps an administrator.
        await SetActorStateAsync(fixture, fixture.OtherActor, ActorState.Disabled);
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(new ActivateSignInConnectionRequest
            { ConnectionId = fixture.Connection, ExpectedRevision = tested.Revision }, Admin(fixture), Ct));
        await SetActorStateAsync(fixture, fixture.OtherActor, ActorState.Active);
        var activated = await gateway.InvokeAsync(new ActivateSignInConnectionRequest { ConnectionId = fixture.Connection, ExpectedRevision = tested.Revision },
            Admin(fixture), Ct);
        Assert.Equal(AccessSignInState.Enabled, activated.State);
    }

    private static async Task SetActorStateAsync(IdentityFixture fixture, Guid actorId, ActorState state)
    {
        await using var db = fixture.SystemDb();
        (await db.Actors.IgnoreQueryFilters().SingleAsync(x => x.ActorId == actorId, Ct)).State = state;
        await db.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task Applying_managed_connections_is_idempotent_and_they_are_read_only_and_stay_allowed()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using (var db = fixture.SystemDb())
        {
            (await db.Installations.SingleAsync(Ct)).SingleTenant = true;
            await db.SaveChangesAsync(Ct);
        }
        using var encryption = new SecretEncryption("test", new Dictionary<string, byte[]> { ["test"] = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32) });
        async Task<ManagedConnectionsResult> ApplyAsync(params ManagedConnectionEntry[] entries)
        {
            await using var db = fixture.SystemDb();
            return await ManagedConnections.ApplyAsync(db, encryption, new() { Connections = entries },
                entries.ToDictionary(x => x.Key, _ => "managed-secret"u8.ToArray()), Ct);
        }
        var entry = new ManagedConnectionEntry { Key = "corp", Name = "Corporate", Issuer = "https://corp.example.test", ClientId = "corfedo",
            ClientSecretFile = "corp.secret", Preferred = true };
        Assert.Equal(1, (await ApplyAsync(entry)).Created);
        Assert.Equal(1, (await ApplyAsync(entry)).Unchanged);
        Assert.Equal(1, (await ApplyAsync(entry with { Issuer = "https://corp2.example.test" })).Changed);
        Guid managed;
        await using (var db = fixture.SystemDb())
        {
            var row = await db.SignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ManagedKey == "corp", Ct);
            Assert.Equal((fixture.Tenant, SignInConnectionState.Enabled, 2L, (long?)2), (row.TenantId, row.State, row.IdentityRevision, row.WorkingRevision));
            Assert.True((await db.TenantSignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == row.ConnectionId, Ct)).Preferred);
            Assert.True(await db.ChangeFeed.AnyAsync(x => x.Kind == ChangeKind.ConnectionConfiguration && x.Key == row.ConnectionId.ToString("D"), Ct));
            managed = row.ConnectionId;
        }

        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var list = await gateway.InvokeAsync(new ListSignInConnectionsRequest(), Admin(fixture), Ct);
        var summary = list.Connections.Single(x => x.ConnectionId == managed);
        Assert.True(summary.Managed);
        await AssertFailsAsync(FailureCode.PermissionDenied, () => gateway.InvokeAsync(new DisableSignInConnectionRequest
            { ConnectionId = managed, ExpectedRevision = summary.Revision }, Admin(fixture), Ct));
        await AssertFailsAsync(FailureCode.PermissionDenied, () => gateway.InvokeAsync(new SetAllowedSignInConnectionsRequest
            { Allowed = [fixture.Connection], Preferred = fixture.Connection, ExpectedAccessRevision = list.AccessRevision }, Admin(fixture), Ct));

        // A connection no longer listed is disabled and no longer preferred.
        Assert.Equal(1, (await ApplyAsync()).Disabled);
        await using var check = fixture.SystemDb();
        Assert.Equal(SignInConnectionState.Disabled, (await check.SignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == managed, Ct)).State);
        Assert.False((await check.TenantSignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == managed, Ct)).Preferred);
    }

    [Fact]
    public async Task Removing_a_draft_deletes_its_configuration_and_secret_and_a_repeat_changes_nothing()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var created = await gateway.InvokeAsync(new CreateSignInConnectionRequest { Name = "Okta", Configuration = Okta, ClientSecret = "okta-secret" },
            Admin(fixture), Ct);
        var remove = new RemoveSignInConnectionRequest { ConnectionId = created.ConnectionId, ExpectedRevision = created.Revision };
        await AssertDeniedAsync(() => gateway.InvokeAsync(remove, Other(fixture), Ct));
        await AssertFailsAsync(FailureCode.RevisionChanged, () => gateway.InvokeAsync(remove with { ExpectedRevision = created.Revision + 1 }, Admin(fixture), Ct));
        await gateway.InvokeAsync(remove, Admin(fixture), Ct);
        await gateway.InvokeAsync(remove, Admin(fixture), Ct);

        // Removed connections are not listed, read, changed or allowed.
        var list = await gateway.InvokeAsync(new ListSignInConnectionsRequest(), Admin(fixture), Ct);
        Assert.DoesNotContain(list.Connections, x => x.ConnectionId == created.ConnectionId);
        await AssertFailsAsync(FailureCode.NotFound, () => gateway.InvokeAsync(new GetSignInConnectionRequest { ConnectionId = created.ConnectionId }, Admin(fixture), Ct));
        await AssertFailsAsync(FailureCode.NotFound, () => gateway.InvokeAsync(new ChangeSignInConnectionRequest { ConnectionId = created.ConnectionId,
            ExpectedRevision = created.Revision + 1, Name = "Okta", Configuration = Okta }, Admin(fixture), Ct));
        await AssertFailsAsync(FailureCode.NotFound, () => gateway.InvokeAsync(new SetAllowedSignInConnectionsRequest
            { Allowed = [fixture.Connection, created.ConnectionId], ExpectedAccessRevision = list.AccessRevision }, Admin(fixture), Ct));

        await using var check = fixture.SystemDb();
        var row = await check.SignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == created.ConnectionId, Ct);
        Assert.Equal((SignInConnectionState.Removed, "Okta", (long?)null, (long?)null), (row.State, row.Name, row.WorkingRevision, row.CandidateRevision));
        Assert.False(await check.SignInConnectionRevisions.IgnoreQueryFilters().AnyAsync(x => x.ConnectionId == created.ConnectionId, Ct));
        // Only the fixture connections' secrets remain.
        Assert.Equal(2, await check.SignInSecrets.IgnoreQueryFilters().CountAsync(x => x.TenantId == fixture.Tenant, Ct));
        var removed = await check.AuditEvents.IgnoreQueryFilters().SingleAsync(x => x.Action == "sign_in.connection.removed", Ct);
        Assert.Equal("Okta", removed.SubjectLabel);
        Assert.Contains("\"draft\"", removed.Detail);
    }

    [Fact]
    public async Task Removing_an_enabled_connection_keeps_an_administrator_able_to_sign_in_and_ends_its_sessions()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using (var db = fixture.SystemDb())
        {
            db.ExternalIdentities.Add(new() { ActorId = fixture.Actor, Issuer = IdentityFixture.Issuer, Subject = "admin", VerifiedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var list = await gateway.InvokeAsync(new ListSignInConnectionsRequest(), Admin(fixture), Ct);
        var current = list.Connections.Single(x => x.ConnectionId == fixture.Connection);
        await AssertFailsAsync(FailureCode.Conflict, () => gateway.InvokeAsync(new RemoveSignInConnectionRequest
            { ConnectionId = fixture.Connection, ExpectedRevision = current.Revision }, Admin(fixture), Ct));

        // A second enabled connection the administrator signs in through makes the first removable.
        var created = await gateway.InvokeAsync(new CreateSignInConnectionRequest { Name = "Okta", Configuration = Okta, ClientSecret = "okta-secret" },
            Admin(fixture), Ct);
        await using (var db = fixture.SystemDb())
        {
            db.ExternalIdentities.Add(new() { ActorId = fixture.Actor, Issuer = Okta.Issuer, Subject = "okta-admin", VerifiedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        var tested = await gateway.InvokeAsync(new RecordSignInTestRequest { ConnectionId = created.ConnectionId, CandidateRevision = 1, Subject = "okta-admin",
            Admitted = true }, AccessTransport.IssuerCompletion(fixture.Authority), Ct);
        await gateway.InvokeAsync(new ActivateSignInConnectionRequest { ConnectionId = created.ConnectionId, ExpectedRevision = tested.Revision }, Admin(fixture), Ct);
        await gateway.InvokeAsync(new SetAllowedSignInConnectionsRequest
            { Allowed = [fixture.Connection, created.ConnectionId], Preferred = fixture.Connection, ExpectedAccessRevision = list.AccessRevision }, Admin(fixture), Ct);
        await gateway.InvokeAsync(new RemoveSignInConnectionRequest { ConnectionId = fixture.Connection, ExpectedRevision = current.Revision }, Admin(fixture), Ct);

        list = await gateway.InvokeAsync(new ListSignInConnectionsRequest(), Admin(fixture), Ct);
        Assert.DoesNotContain(list.Connections, x => x.ConnectionId == fixture.Connection);
        Assert.False(list.Connections.Single(x => x.ConnectionId == created.ConnectionId).Preferred);
        await using var check = fixture.SystemDb();
        Assert.False(await check.TenantSignInConnections.IgnoreQueryFilters().AnyAsync(x => x.ConnectionId == fixture.Connection, Ct));
        // Session rows and upstream identities stay; the session ends because the connection is no longer enabled.
        var session = await check.AuthenticationSessions.IgnoreQueryFilters().SingleAsync(x => x.SessionId == fixture.Session, Ct);
        Assert.Equal(SignInConnectionState.Removed,
            (await check.SignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == session.ConnectionId, Ct)).State);
        Assert.True(await check.ExternalIdentities.IgnoreQueryFilters().AnyAsync(x => x.Issuer == IdentityFixture.Issuer && x.ActorId == fixture.Actor, Ct));
        Assert.Contains("\"enabled\"", (await check.AuditEvents.IgnoreQueryFilters().SingleAsync(x => x.Action == "sign_in.connection.removed", Ct)).Detail);
    }

    [Fact]
    public async Task Removed_connections_do_not_count_towards_the_limit_and_managed_ones_cannot_be_removed()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await using (var db = fixture.SystemDb())
        {
            (await db.Installations.SingleAsync(Ct)).SingleTenant = true;
            await db.SaveChangesAsync(Ct);
            using var encryption = new SecretEncryption("test", new Dictionary<string, byte[]> { ["test"] = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32) });
            await ManagedConnections.ApplyAsync(db, encryption, new()
            {
                Connections = [new() { Key = "corp", Name = "Corporate", Issuer = "https://corp.example.test", ClientId = "corfedo", ClientSecretFile = "corp.secret" }]
            }, new Dictionary<string, byte[]> { ["corp"] = "managed-secret"u8.ToArray() }, Ct);
        }
        using var host = await StartAsync(fixture);
        var gateway = host.Services.GetRequiredService<OperationInvoker>();
        var managed = (await gateway.InvokeAsync(new ListSignInConnectionsRequest(), Admin(fixture), Ct)).Connections.Single(x => x.Managed);
        await AssertFailsAsync(FailureCode.PermissionDenied, () => gateway.InvokeAsync(new RemoveSignInConnectionRequest
            { ConnectionId = managed.ConnectionId, ExpectedRevision = managed.Revision }, Admin(fixture), Ct));

        var create = new CreateSignInConnectionRequest { Name = "Okta", Configuration = Okta, ClientSecret = "okta-secret" };
        var existing = (await gateway.InvokeAsync(new ListSignInConnectionsRequest(), Admin(fixture), Ct)).Connections.Count;
        var last = await gateway.InvokeAsync(create, Admin(fixture), Ct);
        for (var i = existing + 1; i < SignInAdministration.MaximumConnections; i++) last = await gateway.InvokeAsync(create, Admin(fixture), Ct);
        await AssertFailsAsync(FailureCode.ResourceExhausted, () => gateway.InvokeAsync(create, Admin(fixture), Ct));
        await gateway.InvokeAsync(new RemoveSignInConnectionRequest { ConnectionId = last.ConnectionId, ExpectedRevision = last.Revision }, Admin(fixture), Ct);
        await gateway.InvokeAsync(create, Admin(fixture), Ct);
    }

    private static async Task AssertDeniedAsync<T>(Func<ValueTask<T>> call) =>
        Assert.Contains((await Assert.ThrowsAsync<OperationFailure>(() => call().AsTask())).Code, new[] { FailureCode.PermissionDenied, FailureCode.NotFound });

    private static async Task AssertFailsAsync<T>(FailureCode code, Func<ValueTask<T>> call) =>
        Assert.Equal(code, (await Assert.ThrowsAsync<OperationFailure>(() => call().AsTask())).Code);

    private static TrustedInvocation Admin(IdentityFixture fixture) => Trusted(fixture.Authority);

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
