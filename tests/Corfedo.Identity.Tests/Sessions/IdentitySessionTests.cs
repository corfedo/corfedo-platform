using Corfedo.Data.Entities.Audit;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Corfedo.Testing.Processes;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Identity;
using Corfedo.Identity.SignIn;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.Tests.Sessions;

[Trait("Category", "Integration")]
public sealed class IdentitySessionTests
{
    [Fact]
    public async Task Issuer_subject_identifies_actor_while_email_never_links_or_grants_membership()
    {
        await using var fixture = await Prepared();
        await using var host = await AuthenticationTestHost.StartAsync(fixture.Database);
        var known = await host.Sessions.CompleteAsync(Authentication(fixture), Request, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(fixture.Actor, known.Reference.ActorId);
        var other = await host.Sessions.CompleteAsync(Authentication(fixture) with { Subject = "pairwise-subject" }, Request, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotEqual(fixture.Actor, other.Reference.ActorId);
        var differentIssuer = await host.Sessions.CompleteAsync(Authentication(fixture) with
            { ConnectionId = fixture.OtherConnection, Issuer = "https://other.example.test" }, Request, cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotEqual(fixture.Actor, differentIssuer.Reference.ActorId);
        Assert.NotEqual(other.Reference.ActorId, differentIssuer.Reference.ActorId);
        Assert.NotNull(await host.Sessions.GetAsync(other.Reference, fixture.Tenant, TestContext.Current.CancellationToken));
        // The session belongs to the workspace whose host completed the sign-in.
        Assert.Null(await host.Sessions.GetAsync(other.Reference, fixture.OtherTenant, TestContext.Current.CancellationToken));
        await using var db = fixture.SystemDb();
        Assert.False(await db.Memberships.IgnoreQueryFilters([CorfedoQueryFilters.TenantIsolation]).AnyAsync(x => x.ActorId == other.Reference.ActorId, cancellationToken: TestContext.Current.CancellationToken));
        Assert.All(await db.ExternalIdentities.ToListAsync(cancellationToken: TestContext.Current.CancellationToken), x => Assert.Equal("same@example.test", x.Email));
        // Sign-ins appear on the session's workspace without a credential, with the request's metadata.
        var created = await db.AuditEvents.IgnoreQueryFilters().Where(x => x.Action == "session.created").ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, created.Count);
        Assert.All(created, x => Assert.Equal(((Guid?)fixture.Tenant, AuditSourceKind.SignIn, (AuditCredentialKind?)null, "test-agent"),
            (x.TenantId, x.Source, x.CredentialKind, x.UserAgent)));
    }

    [Fact]
    public async Task Sign_in_stores_the_first_identity_name_by_issuer_and_subject_on_every_membership()
    {
        await using var fixture = await Prepared();
        await using var host = await AuthenticationTestHost.StartAsync(fixture.Database);
        async Task<string?[]> Names()
        {
            await using var db = fixture.SystemDb();
            return await db.Memberships.IgnoreQueryFilters([CorfedoQueryFilters.TenantIsolation]).Where(x => x.ActorId == fixture.Actor)
                .OrderBy(x => x.TenantId).Select(x => x.DisplayName).ToArrayAsync(TestContext.Current.CancellationToken);
        }
        var login = await host.Sessions.CompleteAsync(Authentication(fixture) with { DisplayName = "Known Person" }, Request, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(["Known Person", "Known Person"], await Names());
        // The linked identity's issuer orders after the first identity's, so the first name stays.
        var linked = await host.Sessions.CompleteAsync(Authentication(fixture) with { ConnectionId = fixture.OtherConnection, Issuer = "https://other.example.test",
            Subject = "linked-subject", DisplayName = "Linked Name" }, Request, login.Reference, TestContext.Current.CancellationToken);
        Assert.Equal(["Known Person", "Known Person"], await Names());
        await host.Sessions.CompleteAsync(Authentication(fixture), Request, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(["Linked Name", "Linked Name"], await Names());
    }

    [Fact]
    public async Task Concurrent_first_authentications_create_one_actor_and_identity()
    {
        await using var fixture = await Prepared();
        await using var a = await AuthenticationTestHost.StartAsync(fixture.Database);
        await using var b = await AuthenticationTestHost.StartAsync(fixture.Database);
        var input = Authentication(fixture) with { Subject = "new-subject" };
        var results = await Task.WhenAll(a.Sessions.CompleteAsync(input, Request, cancellationToken: TestContext.Current.CancellationToken), b.Sessions.CompleteAsync(input, Request, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(results[0].Reference.ActorId, results[1].Reference.ActorId);
        Assert.NotEqual(results[0].Reference.SessionId, results[1].Reference.SessionId);
        await using var db = fixture.SystemDb();
        Assert.Single(await db.ExternalIdentities.Where(x => x.Subject == input.Subject).ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(await db.AuditEvents.IgnoreQueryFilters().Where(x => x.Action == "identity.created").ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Explicit_link_requires_current_session_advances_security_revision_and_retains_new_connection()
    {
        await using var fixture = await Prepared();
        await using var host = await AuthenticationTestHost.StartAsync(fixture.Database);
        var linked = await host.Sessions.CompleteAsync(Authentication(fixture) with
            { ConnectionId = fixture.OtherConnection, Issuer = "https://other.example.test", Subject = "linked-subject" }, Request, Reference(fixture), TestContext.Current.CancellationToken);
        Assert.Equal(fixture.Actor, linked.Reference.ActorId);
        Assert.Equal(fixture.OtherConnection, linked.Reference.ConnectionId);
        Assert.Equal(2, linked.ActorSecurityRevision);
        Assert.Null(await host.Sessions.GetAsync(Reference(fixture), fixture.Tenant, TestContext.Current.CancellationToken));
        Assert.NotNull(await host.Sessions.GetAsync(linked.Reference, fixture.Tenant, TestContext.Current.CancellationToken));
        await using var db = fixture.SystemDb();
        Assert.Equal(fixture.Actor, (await db.ExternalIdentities.SingleAsync(x => x.Subject == "linked-subject", cancellationToken: TestContext.Current.CancellationToken)).ActorId);
        Assert.Single(await db.AuditEvents.IgnoreQueryFilters().Where(x => x.Action == "identity.linked").ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(2, await ChangeCount(db));
    }

    [Fact]
    public async Task Linking_another_actors_identity_or_using_a_forged_session_has_no_effects()
    {
        await using var fixture = await Prepared();
        await using var host = await AuthenticationTestHost.StartAsync(fixture.Database);
        var conflict = await Assert.ThrowsAsync<OperationFailure>(() => host.Sessions.CompleteAsync(Authentication(fixture) with { Subject = "other-actor" }, Request, Reference(fixture), TestContext.Current.CancellationToken));
        Assert.Equal(FailureCode.Conflict, conflict.Code);
        await Assert.ThrowsAsync<OperationFailure>(() => host.Sessions.CompleteAsync(Authentication(fixture) with { Subject = "unknown" }, Request, Reference(fixture) with { ActorId = fixture.OtherActor }, TestContext.Current.CancellationToken));
        await using var db = fixture.SystemDb();
        Assert.False(await db.ExternalIdentities.AnyAsync(x => x.Subject == "unknown", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(1, (await db.Actors.SingleAsync(x => x.ActorId == fixture.Actor, cancellationToken: TestContext.Current.CancellationToken)).SecurityRevision);
        Assert.Empty(await db.AuditEvents.IgnoreQueryFilters().ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("issuer")]
    [InlineData("configuration-revision")]
    [InlineData("disabled-connection")]
    [InlineData("disabled-actor")]
    [InlineData("revoked-link-session")]
    [InlineData("other-workspace-link-session")]
    [InlineData("connection-not-admitted")]
    [InlineData("unknown-workspace")]
    public async Task Authentication_rechecks_stored_trust_and_current_identity(string failure)
    {
        await using var fixture = await Prepared();
        var input = Authentication(fixture);
        await using (var db = fixture.SystemDb())
        {
            if (failure == "issuer") input = input with { Issuer = "https://untrusted.test" };
            if (failure == "configuration-revision") input = input with { ConnectionRevision = 2 };
            if (failure == "disabled-connection") (await db.SignInConnections.IgnoreQueryFilters().SingleAsync(x => x.ConnectionId == fixture.Connection,
                cancellationToken: TestContext.Current.CancellationToken)).State = SignInConnectionState.Disabled;
            if (failure == "disabled-actor") (await db.Actors.SingleAsync(x => x.ActorId == fixture.Actor, cancellationToken: TestContext.Current.CancellationToken)).State = ActorState.Disabled;
            if (failure == "revoked-link-session") (await db.AuthenticationSessions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).RevokedAt = DateTimeOffset.UtcNow;
            // A link continues a session of the same workspace only.
            if (failure == "other-workspace-link-session") input = input with { TenantId = fixture.OtherTenant };
            // The workspace allows another connection than the one that authenticated.
            if (failure == "connection-not-admitted")
                db.TenantSignInConnections.Remove(await db.TenantSignInConnections.IgnoreQueryFilters().SingleAsync(x => x.TenantId == fixture.Tenant
                    && x.ConnectionId == fixture.Connection, TestContext.Current.CancellationToken));
            if (failure == "unknown-workspace") input = input with { TenantId = Guid.NewGuid() };
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await using var host = await AuthenticationTestHost.StartAsync(fixture.Database);
        await Assert.ThrowsAsync<OperationFailure>(() => host.Sessions.CompleteAsync(input, Request, failure is "revoked-link-session" or "other-workspace-link-session" ? Reference(fixture) : null, TestContext.Current.CancellationToken));
        await using var check = fixture.SystemDb();
        Assert.Single(await check.AuthenticationSessions.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await check.AuditEvents.IgnoreQueryFilters().ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Revocation_is_idempotent_and_commits_session_revision_audit_and_change()
    {
        await using var fixture = await Prepared();
        await using var host = await AuthenticationTestHost.StartAsync(fixture.Database);
        var reference = Reference(fixture);
        Assert.NotNull(await host.Sessions.GetAsync(reference, fixture.Tenant, TestContext.Current.CancellationToken));
        await host.Sessions.RevokeAsync(reference, Request, TestContext.Current.CancellationToken);
        await host.Sessions.RevokeAsync(reference, Request, TestContext.Current.CancellationToken);
        Assert.Null(await host.Sessions.GetAsync(reference, fixture.Tenant, TestContext.Current.CancellationToken));
        await using var db = fixture.SystemDb();
        Assert.Equal(2, (await db.AuthenticationSessions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision);
        // Sign-out is the session's own action on its workspace, with the session as the credential and the request's metadata.
        var revoked = Assert.Single(await db.AuditEvents.IgnoreQueryFilters().ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(("session.revoked", (Guid?)fixture.Tenant, fixture.Actor, AuditSourceKind.SignIn, (AuditCredentialKind?)AuditCredentialKind.Session,
            (Guid?)fixture.Session, "test-agent", "192.0.2.1"), (revoked.Action, revoked.TenantId, revoked.ActorId, revoked.Source, revoked.CredentialKind,
            revoked.CredentialReference, revoked.UserAgent, revoked.NetworkAddress));
        Assert.Contains(await db.AuditEventReferences.IgnoreQueryFilters().Where(x => x.AuditEventId == revoked.AuditEventId)
            .Select(x => x.Role).ToListAsync(TestContext.Current.CancellationToken), x => x == AuditReferenceRole.Owner);
        Assert.Equal(1, await ChangeCount(db));
    }

    [Fact]
    public async Task Link_failure_after_SQL_save_rolls_back_identity_revision_session_audit_and_change()
    {
        await using var fixture = await Prepared();
        var fault = new RollbackAfterSave(async (db, token) =>
        {
            Assert.Equal(2, (await db.Actors.SingleAsync(x => x.ActorId == fixture.Actor, token)).SecurityRevision);
            Assert.Equal(2, await db.AuthenticationSessions.CountAsync(token));
            Assert.Equal(2, await db.AuditEvents.IgnoreQueryFilters([CorfedoQueryFilters.AuditAccess]).CountAsync(token));
            Assert.Equal(2, await db.ChangeFeed.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).CountAsync(token));
        });
        await using var host = await AuthenticationTestHost.StartAsync(fixture.Database, fault);
        // The completion stands for the sign-in callback request; the host's background saves pass.
        using (DatabaseCommandCapture.BeginRequest())
            await Assert.ThrowsAsync<InjectedCommitFailure>(() => host.Sessions.CompleteAsync(Authentication(fixture) with { Subject = "new-link" }, Request, Reference(fixture), TestContext.Current.CancellationToken));
        Assert.True(fault.Observed);
        await using var db = fixture.SystemDb();
        Assert.Equal(1, (await db.Actors.SingleAsync(x => x.ActorId == fixture.Actor, cancellationToken: TestContext.Current.CancellationToken)).SecurityRevision);
        Assert.Single(await db.AuthenticationSessions.ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.False(await db.ExternalIdentities.AnyAsync(x => x.Subject == "new-link", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(await db.AuditEvents.IgnoreQueryFilters().ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, await ChangeCount(db));
    }

    // Identity subscribers observe committed session and actor changes independently.
    [Fact]
    public async Task Committed_session_and_actor_changes_reach_every_identity_subscriber()
    {
        await using var fixture = await Prepared();
        var first = new RecordingSubscriber();
        var second = new RecordingSubscriber();
        await using var a = await ChangeFeedReplica.StartAsync(fixture.Database.ConnectionString, first);
        await using var b = await ChangeFeedReplica.StartAsync(fixture.Database.ConnectionString, second);
        await using var host = await AuthenticationTestHost.StartAsync(fixture.Database);
        await host.Sessions.RevokeAsync(Reference(fixture), Request, TestContext.Current.CancellationToken);
        await Eventual.UntilAsync(() => Task.FromResult(first.Rows.Any(x => x.Kind == Corfedo.Data.Entities.System.ChangeKind.SessionSecurity)
            && second.Rows.Any(x => x.Kind == Corfedo.Data.Entities.System.ChangeKind.SessionSecurity)), "session revocation on both replicas");
        var login = await host.Sessions.CompleteAsync(Authentication(fixture), Request, cancellationToken: TestContext.Current.CancellationToken);
        await host.Sessions.CompleteAsync(Authentication(fixture) with { Subject = "linked" }, Request, login.Reference, TestContext.Current.CancellationToken);
        await Eventual.UntilAsync(() => Task.FromResult(first.Rows.Any(x => x.Kind == Corfedo.Data.Entities.System.ChangeKind.ActorSecurity)
            && second.Rows.Any(x => x.Kind == Corfedo.Data.Entities.System.ChangeKind.ActorSecurity)), "linked identity changes on both replicas");
    }

    private static readonly RequestOrigin Request = new() { CorrelationId = Guid.NewGuid(), UserAgent = "test-agent", NetworkAddress = System.Net.IPAddress.Parse("192.0.2.1") };

    private static ExternalAuthentication Authentication(IdentityFixture f) => new()
    {
        ConnectionId = f.Connection, ConnectionRevision = 1, TenantId = f.Tenant, Issuer = "https://issuer.example.test", Subject = "known-subject",
        Email = "same@example.test"
    };
    private static SessionReference Reference(IdentityFixture f) => new() { ActorId = f.Actor, ConnectionId = f.Connection, SessionId = f.Session };
    private static async Task<IdentityFixture> Prepared()
    {
        var fixture = await IdentityFixture.CreateAsync();
        try
        {
            await using var db = fixture.SystemDb();
            db.ExternalIdentities.AddRange(new() { Issuer = "https://issuer.example.test", Subject = "known-subject", ActorId = fixture.Actor, Email = "same@example.test" },
                new() { Issuer = "https://issuer.example.test", Subject = "other-actor", ActorId = fixture.OtherActor, Email = "same@example.test" });
            db.TenantSignInConnections.Add(new() { TenantId = fixture.Tenant, ConnectionId = fixture.OtherConnection });
            await db.SaveChangesAsync();
            return fixture;
        }
        catch { await fixture.DisposeAsync(); throw; }
    }
    private static Task<int> ChangeCount(CorfedoDbContext db) =>
        db.ChangeFeed.CountAsync(x => x.Kind == Corfedo.Data.Entities.System.ChangeKind.ActorSecurity || x.Kind == Corfedo.Data.Entities.System.ChangeKind.SessionSecurity);
}
