using System.Security.Claims;
using System.Text.RegularExpressions;
using Corfedo.Contracts.Identity;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Changes;
using Corfedo.Identity.Sessions;
using Corfedo.Identity.SignIn;
using Corfedo.Runtime.Snapshots;
using Corfedo.Testing.Changes;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Postgres;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Corfedo.Identity.Tests.Sessions;

// Browser admission holds sessions, tickets and tenant sign-in policies. Every mutation of their rows records a change in its
// transaction, and the sources map that change to a tag the affected held values carry.
[Trait("Category", "Integration")]
public sealed partial class BrowserAdmissionCoverageTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Every writer of a session, actor security or connection configuration row, and the test of its transaction: revocation in
    // IdentitySessionTests.Revocation_is_idempotent_and_commits_session_revision_audit_and_change, sign-in and linking in
    // IdentitySessionTests.Link_failure_after_SQL_save_rolls_back_identity_revision_session_audit_and_change, tickets below; sign-in
    // connection writers in SignInConnectionTests and SetupTests;
    // member removal in MembershipTests.Removal_ends_access_credentials_and_personal_contexts_in_the_workspace_and_keeps_search_history.
    // Tenant access writers, which tenant sign-in policies follow, are listed by ChangeAnnouncementTests.
    private static readonly (string File, ChangeKind Kind)[] Writers =
    [
        ("src/Corfedo.Features/Access/SignIn/ManagedSignInConnections.cs", ChangeKind.ConnectionConfiguration),
        ("src/Corfedo.Features/Access/SignIn/SignInAdministration.cs", ChangeKind.ConnectionConfiguration),
        ("src/Corfedo.Identity/Admission/BrowserAdmissionEvidence.cs", ChangeKind.SessionSecurity),
        ("src/Corfedo.Identity/SignIn/AuthenticateExternalIdentity.cs", ChangeKind.ActorSecurity),
        ("src/Corfedo.Identity/SignIn/AuthenticateExternalIdentity.cs", ChangeKind.SessionSecurity),
        ("src/Corfedo.Identity/ClientConnections/MemberCredentialRevocation.cs", ChangeKind.SessionSecurity),
        ("src/Corfedo.Identity/Sessions/PostgresBrowserTickets.cs", ChangeKind.SessionSecurity),
        ("src/Corfedo.Identity/Sessions/RevokeAuthenticationSession.cs", ChangeKind.SessionSecurity)
    ];

    [Fact]
    public void Every_browser_admission_writer_is_listed()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "Corfedo.slnx"))) root = root.Parent!;
        var recorded = new List<(string, ChangeKind)>();
        foreach (var path in Directory.EnumerateFiles(Path.Combine(root.FullName, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var file = Path.GetRelativePath(root.FullName, path).Replace('\\', '/');
            if (file.Contains("/obj/", StringComparison.Ordinal) || file.Contains("/bin/", StringComparison.Ordinal)) continue;
            foreach (Match match in Announcement().Matches(File.ReadAllText(path))) recorded.Add((file, Enum.Parse<ChangeKind>(match.Groups["kind"].Value)));
        }
        Assert.Equal(Writers.Order(), recorded.Distinct().Order());
    }

    [GeneratedRegex(@"ChangeFeed\.Record\(\s*\w+,\s*ChangeKind\.(?<kind>SessionSecurity|ActorSecurity|ConnectionConfiguration)\b")]
    private static partial Regex Announcement();

    // Each announced row reaches exactly the held values that depend on it, and is conservative for loads in flight.
    [Fact]
    public void Each_announced_row_maps_to_a_tag_of_the_values_that_depend_on_it()
    {
        var options = new DbContextOptionsBuilder<CorfedoDbContext>().Options;
        var (sessionSource, ticketSource, policySource) = (new BrowserSessionSource(options), new BrowserTicketSource(options), new TenantSignInPolicySource(options));
        var (session, actor, tenant, other) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var held = new StoredBrowserSession { SessionId = session, ActorId = actor, ConnectionId = Guid.NewGuid(), TenantId = tenant, Revision = 1, ExpiresAt = DateTimeOffset.UtcNow,
            ActorSecurityRevision = 1, CurrentActorSecurityRevision = 1, ActorState = ActorState.Active, ActorKind = ActorKind.User, ConnectionEnabled = true, IdentityRevision = 1, CurrentIdentityRevision = 1, UpstreamAmr = [] };
        var ticket = new StoredBrowserTicket { ProtectedTicket = [1], SessionId = session, ExpiresAt = DateTimeOffset.UtcNow };
        var policy = new TenantSignInPolicy { TenantId = tenant, Connections = [] };
        static ChangeFeedRow Row(ChangeKind kind, Guid? tenant, Guid? key) => new() { Kind = kind, TenantId = tenant, Key = key?.ToString("D"), Revision = 2 };
        var cases = new (string Change, ChangeFeedRow Row, bool Session, bool Ticket, bool Policy)[]
        {
            ("session revocation, ticket renewal or removal", Row(ChangeKind.SessionSecurity, null, session), true, true, false),
            ("another session", Row(ChangeKind.SessionSecurity, null, other), false, false, false),
            ("actor security revision", Row(ChangeKind.ActorSecurity, null, actor), true, false, false),
            ("another actor", Row(ChangeKind.ActorSecurity, null, other), false, false, false),
            ("tenant allowed set or state", Row(ChangeKind.TenantAccess, tenant, null), false, false, true),
            ("another tenant", Row(ChangeKind.TenantAccess, other, null), false, false, false),
            ("sign-in connection change without a tenant", Row(ChangeKind.ConnectionConfiguration, null, other), true, false, true),
            ("the tenant's connection configuration", Row(ChangeKind.ConnectionConfiguration, tenant, other), true, false, true),
            ("another tenant's connection configuration", Row(ChangeKind.ConnectionConfiguration, other, other), true, false, false),
            ("membership and its credential revision", Row(ChangeKind.MemberAccess, tenant, actor), true, false, false),
            ("another member", Row(ChangeKind.MemberAccess, tenant, other), false, false, false),
            ("the actor's membership elsewhere", Row(ChangeKind.MemberAccess, other, actor), false, false, false)
        };
        foreach (var (change, row, sessionAffected, ticketAffected, policyAffected) in cases)
        {
            Assert.True(sessionAffected == Affects(sessionSource, session, held, row), change);
            Assert.True(ticketAffected == Affects(ticketSource, "hash", ticket, row), change);
            Assert.True(policyAffected == Affects(policySource, tenant, policy, row), change);
            if (sessionAffected) Assert.True(sessionSource.MayAffectLoading(session, row), change);
            if (ticketAffected) Assert.True(ticketSource.MayAffectLoading("hash", row), change);
            if (policyAffected) Assert.True(policySource.MayAffectLoading(tenant, row), change);
        }
    }

    private static bool Affects<TKey, TValue>(ISnapshotSource<TKey, TValue> source, TKey key, TValue value, ChangeFeedRow row) where TKey : notnull where TValue : class
    {
        var (held, changed) = (new List<SnapshotTag>(), new List<SnapshotTag>());
        source.Tags(key, value, held);
        source.Changed(row, changed);
        return changed.Contains(SnapshotTag.All) || changed.Intersect(held).Any();
    }

    // Ticket renewal and removal announce the session in the transaction that changes the ticket row.
    [Theory]
    [InlineData("renew")]
    [InlineData("remove")]
    public async Task Ticket_writes_record_the_session_change_in_their_transaction(string write)
    {
        await using var fixture = await IdentityFixture.CreateAsync();
        var connection = await fixture.Database.CreateAuthenticationConnectionAsync();
        var handle = await Tickets(connection).StoreAsync(Ticket(fixture), Ct);
        var before = await SessionChangesAsync(fixture);
        var rollback = new RollbackAfterSave(async (db, ct) =>
            Assert.Equal(before + 1, await db.ChangeFeed.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).CountAsync(x => x.Kind == ChangeKind.SessionSecurity, ct)));
        // The write stands for the request that renews or removes the ticket.
        using (DatabaseCommandCapture.BeginRequest())
            await Assert.ThrowsAsync<InjectedCommitFailure>(() => Write(Tickets(connection, rollback)));
        Assert.True(rollback.Observed);
        Assert.Equal(before, await SessionChangesAsync(fixture));
        await Write(Tickets(connection));
        await using var check = fixture.SystemDb();
        var row = await check.ChangeFeed.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).Where(x => x.Kind == ChangeKind.SessionSecurity)
            .OrderBy(x => x.Id).LastAsync(Ct);
        Assert.Equal((fixture.Session.ToString("D"), 1L), (row.Key, row.Revision));
        Assert.Equal(before + 1, await SessionChangesAsync(fixture));
        Assert.Equal(write == "renew" ? 1 : 0, await check.BrowserTickets.CountAsync(Ct));

        Task Write(PostgresBrowserTickets tickets) => write == "renew" ? tickets.RenewAsync(handle, Ticket(fixture), Ct) : tickets.RemoveAsync(handle, Ct);
    }

    private static async Task<int> SessionChangesAsync(IdentityFixture fixture)
    {
        await using var db = fixture.SystemDb();
        return await db.ChangeFeed.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).CountAsync(x => x.Kind == ChangeKind.SessionSecurity, Ct);
    }

    private static readonly IDataProtectionProvider Protection = new EphemeralDataProtectionProvider();

    private static PostgresBrowserTickets Tickets(string connection, RollbackAfterSave? fault = null)
    {
        var builder = new DbContextOptionsBuilder<CorfedoDbContext>(ProductDatabaseOptions.Create(connection));
        if (fault is not null) builder.AddInterceptors(fault);
        var options = builder.Options;
        return new(options, Protection, TimeProvider.System,
            new(BrowserTicketSource.Name, BrowserTicketSource.Kinds, new BrowserTicketSource(options), new(), FeedClocks.Fresh(), TimeProvider.System, NullLogger<SnapshotStore<string, StoredBrowserTicket>>.Instance),
            new(BrowserSessionSource.Name, BrowserSessionSource.Kinds, new BrowserSessionSource(options), new(), FeedClocks.Fresh(), TimeProvider.System, NullLogger<SnapshotStore<Guid, StoredBrowserSession>>.Instance));
    }

    private static AuthenticationTicket Ticket(IdentityFixture fixture) => new(new ClaimsPrincipal(new ClaimsIdentity([
        new(AuthenticationIdentity.ActorClaim, fixture.Actor.ToString("D")), new(AuthenticationIdentity.SessionClaim, fixture.Session.ToString("D")),
        new(AuthenticationIdentity.ConnectionClaim, fixture.Connection.ToString("D"))], AuthenticationIdentity.BrowserScheme)),
        new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(30) }, AuthenticationIdentity.BrowserScheme);
}
