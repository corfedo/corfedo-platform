using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Data.Entities.Audit;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Audit;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Data.Tests.Context;

[Trait("Category", "Integration")]
public sealed class AuditRecordTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly AuditLog Audit = new(TimeProvider.System);
    private IdentityFixture _f = null!;

    public async ValueTask InitializeAsync() => _f = await IdentityFixture.CreateAsync();
    public ValueTask DisposeAsync() => _f.DisposeAsync();

    private CorfedoDbContext Open(DatabaseAccessKind kind, Guid? tenant = null, Guid? actor = null) =>
        new(ProductDatabaseOptions.Create(_f.Database.ConnectionString), new() { Kind = kind, TenantId = tenant, ActorId = actor });

    private AuditEntry GroupCreated => AuditActions.GroupCreated.For(AuditRef.Group(_f.Group, "A"));

    [Theory]
    [InlineData("tenant-own", true)]
    [InlineData("tenant-other", false)]
    [InlineData("tenant-installation", false)]
    [InlineData("system-own", true)]
    [InlineData("system-other", false)]
    [InlineData("unbound-installation", true)]
    [InlineData("unbound-tenant", true)]
    public async Task Tenant_scope_matches_a_tenant_bound_context_and_unbound_system_is_trusted(string write, bool accepted)
    {
        await using var db = write switch
        {
            "tenant-own" or "tenant-other" or "tenant-installation" => Open(DatabaseAccessKind.Tenant, _f.Tenant, _f.Actor),
            "system-own" or "system-other" => Open(DatabaseAccessKind.System, _f.Tenant),
            _ => Open(DatabaseAccessKind.System)
        };
        var source = AuditSource.Worker(_f.SystemActor, "test", write.EndsWith("other") ? _f.OtherTenant : _f.Tenant);
        Audit.Append(db, source, write.EndsWith("installation") ? AuditActions.IdentityLinked.For(AuditRef.Actor(_f.Actor)) : GroupCreated);
        await AssertSaveAsync(db, accepted);
    }

    [Theory]
    [InlineData("installation-own", true)]
    [InlineData("installation-other-actor", false)]
    [InlineData("session-created", true)]
    [InlineData("session-created-unpaired", false)]
    [InlineData("session-created-other-tenant", false)]
    [InlineData("session-revoked", true)]
    [InlineData("session-revoked-unpaired", false)]
    [InlineData("tenant-unpaired", false)]
    public async Task Identity_writes_its_actor_rows_and_tenant_rows_only_with_their_session(string write, bool accepted)
    {
        await using var db = Open(DatabaseAccessKind.Identity, actor: _f.Actor);
        var session = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        if (write is "session-created" or "session-created-other-tenant")
            db.AuthenticationSessions.Add(new() { SessionId = session, ActorId = _f.Actor, ConnectionId = _f.Connection, TenantId = _f.Tenant,
                ActorSecurityRevision = 1, IdentityRevision = 1, CreatedAt = now, ExpiresAt = now.AddHours(1) });
        if (write == "session-revoked")
        {
            session = _f.Session;
            var row = await db.AuthenticationSessions.IgnoreQueryFilters([CorfedoQueryFilters.IdentityAccess]).SingleAsync(x => x.SessionId == session, Ct);
            row.RevokedAt = now; row.Revision++;
        }
        var signIn = AuditSource.SignIn(_f.Actor, write.EndsWith("other-tenant") ? _f.OtherTenant : _f.Tenant, new RequestOrigin { CorrelationId = Guid.NewGuid() });
        AuditEntry entry = write switch
        {
            "installation-own" => AuditActions.IdentityLinked.For(AuditRef.Actor(_f.Actor)),
            "installation-other-actor" => AuditActions.IdentityLinked.For(AuditRef.Actor(_f.OtherActor)),
            "session-revoked" or "session-revoked-unpaired" => AuditActions.SessionRevoked.For(AuditRef.Session(write == "session-revoked" ? session : _f.Session),
                new() { Cause = SessionRevocationCause.SignedOut }),
            "tenant-unpaired" => GroupCreated,
            _ => AuditActions.SessionCreated.For(AuditRef.Session(session))
        };
        Audit.Append(db, write == "installation-other-actor" ? signIn with { ActorId = _f.OtherActor } : signIn, entry);
        await AssertSaveAsync(db, accepted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Setup_writes_installation_identity_created_only_with_the_subject_identity(bool paired)
    {
        await using var db = Open(DatabaseAccessKind.System, _f.Tenant);
        if (paired)
            db.ExternalIdentities.Add(new() { Issuer = IdentityFixture.Issuer, Subject = "new-user", ActorId = _f.OtherActor });
        Audit.Append(db, AuditSource.Worker(_f.SystemActor, "setup"), AuditActions.IdentityCreated.For(AuditRef.Actor(_f.OtherActor)));
        await AssertSaveAsync(db, paired);
    }

    [Theory]
    [InlineData("alone")]
    [InlineData("tenant")]
    [InlineData("time")]
    public async Task A_reference_is_written_only_with_its_event(string write)
    {
        await using var db = Open(DatabaseAccessKind.System);
        Audit.Append(db, AuditSource.Worker(_f.SystemActor, "test", _f.Tenant), GroupCreated.With(AuditReferenceRole.Member, AuditRef.Actor(_f.Actor)));
        var row = db.AuditEvents.Local.Single();
        var reference = db.AuditEventReferences.Local.Single(x => x.Role == AuditReferenceRole.Member);
        switch (write)
        {
            case "alone":
                await db.SaveChangesAsync(Ct);
                db.AuditEventReferences.Add(new() { AuditEventId = row.AuditEventId, TenantId = row.TenantId, CreatedAt = row.CreatedAt,
                    Role = AuditReferenceRole.Holder, Kind = AuditObjectKind.Group, Key = _f.Group.ToString("D") });
                break;
            case "tenant": reference.TenantId = _f.OtherTenant; break;
            case "time": reference.CreatedAt = row.CreatedAt.AddSeconds(1); break;
        }
        await AssertSaveAsync(db, accepted: false);
    }

    [Fact]
    public async Task Saves_of_one_transaction_share_a_change_set_and_a_rollback_leaves_no_rows()
    {
        await using (var db = Open(DatabaseAccessKind.System))
        {
            var source = AuditSource.Worker(_f.SystemActor, "test", _f.Tenant);
            await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
            {
                Audit.Append(db, source, GroupCreated);
                await db.SaveChangesAsync(Ct);
                Audit.Append(db, source, AuditActions.GroupMemberAdded.For(AuditRef.Group(_f.Group, "A")).With(AuditReferenceRole.Member, AuditRef.Actor(_f.Actor)));
                await db.SaveChangesAsync(Ct);
                await transaction.CommitAsync(Ct);
            }
            Audit.Append(db, source, GroupCreated);
            await db.SaveChangesAsync(Ct);
            await using (var transaction = await db.Database.BeginTransactionAsync(Ct))
            {
                Audit.Append(db, source, AuditActions.GroupDeleted.For(AuditRef.Group(_f.Group, "A"), new() { Members = 1, TenantRoles = 0, RepositoryBindings = 0 })
                    .With(AuditReferenceRole.Member, AuditRef.Actor(_f.Actor)));
                await db.SaveChangesAsync(Ct);
                Audit.Append(db, source, GroupCreated);
                await db.SaveChangesAsync(Ct);
                await transaction.RollbackAsync(Ct);
            }
        }
        await using var observer = _f.SystemDb();
        var events = await observer.AuditEvents.IgnoreQueryFilters().OrderBy(x => x.CreatedAt).ToListAsync(Ct);
        Assert.Equal(["group.created", "group.member.added", "group.created"], events.Select(x => x.Action));
        Assert.Equal(events[0].ChangeSetId, events[1].ChangeSetId);
        Assert.NotEqual(events[0].ChangeSetId, events[2].ChangeSetId);
        var references = await observer.AuditEventReferences.IgnoreQueryFilters().ToListAsync(Ct);
        Assert.Equal(4, references.Count);
        Assert.All(references, x => Assert.Contains(events, e => e.AuditEventId == x.AuditEventId));
    }

    [Fact]
    public async Task Direct_calls_record_their_credential_and_ingress_and_run_bound_calls_record_the_run()
    {
        var direct = _f.Authority with
        {
            Provenance = _f.Authority.Provenance with { UserAgent = "browser/1", NetworkAddress = "192.0.2.7", ClientName = "web", ClientVersion = "1.2" }
        };
        var run = _f.Authority with
        {
            Provenance = direct.Provenance with { Channel = InvocationChannel.Ai, RunId = Guid.NewGuid(), ToolInvocationId = Guid.NewGuid() }
        };
        await using (var db = Open(DatabaseAccessKind.Tenant, _f.Tenant, _f.Actor))
        {
            Audit.Append(db, AuditSource.Invocation(direct), GroupCreated);
            Audit.Append(db, AuditSource.Invocation(run), AuditActions.GroupChanged.For(AuditRef.Group(_f.Group, "A"), new() { Name = new() { From = "A", To = "B" } }));
            await db.SaveChangesAsync(Ct);
        }
        await using var observer = _f.TenantDb();
        var rows = await observer.AuditEvents.ToDictionaryAsync(x => x.Action, Ct);
        var browser = rows["group.created"];
        Assert.Equal((AuditSourceKind.Invocation, (AuditChannel?)AuditChannel.Browser, (AuditCredentialKind?)AuditCredentialKind.Session, (Guid?)_f.Session,
            (Guid?)null, "browser/1", "192.0.2.7", "web", "1.2", direct.Provenance.CorrelationId), (browser.Source, browser.Channel, browser.CredentialKind,
            browser.CredentialReference, browser.RunId, browser.UserAgent, browser.NetworkAddress, browser.ClientName, browser.ClientVersion, browser.CorrelationId));
        var agent = rows["group.changed"];
        Assert.Equal(((AuditChannel?)AuditChannel.Ai, (AuditChannel?)AuditChannel.Browser, (AuditCredentialKind?)null, (Guid?)null, run.Provenance.RunId,
            run.Provenance.ToolInvocationId, (string?)null, (string?)null, run.Provenance.CorrelationId), (agent.Channel, agent.Origin, agent.CredentialKind,
            agent.CredentialReference, agent.RunId, agent.ToolInvocationId, agent.UserAgent, agent.NetworkAddress, agent.CorrelationId));
        var renamed = System.Text.Json.JsonDocument.Parse(agent.Detail!).RootElement.GetProperty("name");
        Assert.Equal(("A", "B"), (renamed.GetProperty("from").GetString(), renamed.GetProperty("to").GetString()));
    }

    [Fact]
    public async Task A_members_activity_pages_actor_and_reference_matches_without_duplicates_or_gaps()
    {
        var member = AuditRef.Actor(_f.OtherActor);
        var source = AuditSource.Worker(_f.SystemActor, "test", _f.Tenant);
        var start = new DateTimeOffset(2026, 10, 22, 8, 0, 0, TimeSpan.Zero);
        var expected = new List<Guid>();
        await using (var db = Open(DatabaseAccessKind.System))
        {
            void Add(AuditSource by, AuditEntry entry, int minute, bool matches)
            {
                var before = db.AuditEvents.Local.Select(x => x.AuditEventId).ToHashSet();
                Audit.Append(db, by, entry.WithTime(start.AddMinutes(minute)));
                if (matches) expected.Add(db.AuditEvents.Local.Single(x => !before.Contains(x.AuditEventId)).AuditEventId);
            }
            // The member as actor, as a reference, as both, under two roles, at an equal time, and an unrelated change.
            Add(source with { ActorId = _f.OtherActor }, GroupCreated, 1, true);
            Add(source, AuditActions.GroupMemberAdded.For(AuditRef.Group(_f.Group, "A")).With(AuditReferenceRole.Member, member), 2, true);
            Add(source with { ActorId = _f.OtherActor }, AuditActions.MembershipChanged.For(member, new() { Role = new() { From = "member", To = "admin" } }), 3, true);
            Add(source, AuditActions.RepositoryGrantAdded.For(AuditRef.Repository(1, "r"), new() { Role = "reader" }).With(AuditReferenceRole.Holder, member)
                .With(AuditReferenceRole.Owner, member), 3, true);
            Add(source, AuditActions.GroupDeleted.For(AuditRef.Group(_f.Group, "A"), new() { Members = 0, TenantRoles = 0, RepositoryBindings = 0 }), 4, false);
            Add(source with { ActorId = _f.OtherActor }, GroupCreated, 5, true);
            await db.SaveChangesAsync(Ct);
        }

        await using var tenant = _f.TenantDb();
        var pages = new List<Guid[]>();
        (DateTimeOffset At, Guid Id)? cursor = null;
        while (true)
        {
            var key = member.Key;
            var matches = tenant.AuditEvents.Where(x => x.ActorId == _f.OtherActor).Select(x => new { x.CreatedAt, x.AuditEventId })
                .Union(tenant.AuditEventReferences.Where(x => x.Kind == AuditObjectKind.Actor && x.Key == key).Select(x => new { x.CreatedAt, x.AuditEventId }));
            if (cursor is { } c)
                matches = matches.Where(x => x.CreatedAt < c.At || x.CreatedAt == c.At && x.AuditEventId.CompareTo(c.Id) < 0);
            var page = await matches.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.AuditEventId).Take(2).ToArrayAsync(Ct);
            if (page.Length == 0) break;
            pages.Add([.. page.Select(x => x.AuditEventId)]);
            cursor = (page[^1].CreatedAt, page[^1].AuditEventId);
        }
        Assert.Equal([2, 2, 1], pages.Select(x => x.Length));
        Assert.Equal(expected.Order(), pages.SelectMany(x => x).Order());
    }

    private static async Task AssertSaveAsync(CorfedoDbContext db, bool accepted)
    {
        if (accepted) await db.SaveChangesAsync(Ct);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync(Ct));
    }
}
