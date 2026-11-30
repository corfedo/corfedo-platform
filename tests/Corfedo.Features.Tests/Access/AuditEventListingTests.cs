using System.Text.Json;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Audit;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Identity;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Features.Tests.Access;

[Trait("Category", "Integration")]
public sealed class AuditEventListingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Audit_readers_page_the_workspace_log_newest_first_without_gaps()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await SeedAsync(fixture);
        using var host = await StartAsync(fixture);

        var listed = new List<AuditEventSummary>();
        string? cursor = null;
        do
        {
            var page = await Invoke(host, new ListAuditEventsRequest { Limit = 2, Cursor = cursor }, fixture.Authority);
            Assert.True(page.Events.Count <= 2);
            listed.AddRange(page.Events);
            cursor = page.NextCursor;
        } while (cursor is not null);
        // Two events share a time; the ID breaks the tie. The other tenant's and the installation's events are not listed.
        Assert.Equal(seeded.OrderByDescending(x => x.At).ThenByDescending(x => x.Id).Select(x => x.Id), listed.Select(x => x.AuditEventId));

        var admitted = listed.Single(x => x.Action == AuditActions.MembershipAdmitted.Name);
        Assert.Equal((AuditEventSource.SignIn, (InvocationChannel?)null), (admitted.Source, admitted.Channel));
        Assert.Equal(new AuditObject { Type = AuditObjectType.Actor, Key = fixture.OtherActor.ToString("D"), Name = "Other person" }, admitted.Subject);
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse("""{"admission":"created"}"""), JsonElement.Parse(admitted.Detail!)));
        var added = listed.Single(x => x.Action == AuditActions.GroupMemberAdded.Name);
        Assert.Equal(("Admin", false, InvocationChannel.Browser), (added.ActorName, added.ActorIsSystem, added.Channel));
        Assert.Equal(new AuditObject { Type = AuditObjectType.Group, Key = fixture.Group.ToString("D"), Name = "Reviewers" }, added.Subject);
        Assert.Equal(AuditObjectRole.Member, Assert.Single(added.References).Role);
        Assert.Equal("Other person", added.References[0].Object.Name);
        var published = listed.Single(x => x.Action == AuditActions.BuildPublished.Name);
        Assert.Equal((true, (string?)null, AuditEventSource.Worker, "indexing"), (published.ActorIsSystem, published.ActorName, published.Source, published.SourceName));

        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await Invoke(host, new ListAuditEventsRequest { Cursor = "bm90LWEtY3Vyc29y" }, fixture.Authority))).Code);
    }

    // Each first page is recorded with its filters; later pages are not, and their signed cursors page only the filters they came from.
    [Fact]
    public async Task First_page_reads_are_audited_with_their_filters_and_cursors_are_bound_to_them()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await SeedAsync(fixture);
        using var host = await StartAsync(fixture);
        var filtered = new ListAuditEventsRequest { ActorId = fixture.Actor, Categories = [AuditEventCategory.Access], To = Start.AddHours(1), Limit = 1 };

        var first = await Invoke(host, filtered, fixture.Authority);
        var second = await Invoke(host, filtered with { Cursor = first.NextCursor }, fixture.Authority);
        Assert.Equal([AuditActions.GroupMemberAdded.Name, AuditActions.GroupCreated.Name], first.Events.Concat(second.Events).Select(x => x.Action));
        await Invoke(host, new ListAuditEventsRequest { Kind = AuditEventKind.Activity, From = Start }, fixture.Authority);

        await using var db = fixture.TenantDb();
        var views = await db.AuditEvents.AsNoTracking().Where(x => x.Action == AuditActions.AuditViewed.Name).OrderBy(x => x.CreatedAt).ToListAsync(Ct);
        Assert.Equal(2, views.Count);
        Assert.All(views, x => Assert.Equal((fixture.Actor, AuditObjectKind.Tenant), (x.ActorId, x.SubjectKind)));
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse($$"""{"categories":["access"],"until":"{{Start.AddHours(1):yyyy-MM-ddTHH:mm:ssK}}"}"""),
            JsonElement.Parse(views[0].Detail!)));
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse($$"""{"categories":[],"kind":"activity","since":"{{Start:yyyy-MM-ddTHH:mm:ssK}}"}"""),
            JsonElement.Parse(views[1].Detail!)));
        var person = await db.AuditEventReferences.AsNoTracking().SingleAsync(x => x.AuditEventId == views[0].AuditEventId && x.Role == AuditReferenceRole.Member, Ct);
        Assert.Equal((AuditObjectKind.Actor, fixture.Actor.ToString("D")), (person.Kind, person.Key));
        Assert.False(await db.AuditEventReferences.AnyAsync(x => x.AuditEventId == views[1].AuditEventId && x.Role == AuditReferenceRole.Member, Ct));

        // The cursor of one filter set, or of another caller, does not page anything else.
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await Invoke(host, filtered with { Categories = [AuditEventCategory.SignIn], Cursor = first.NextCursor }, fixture.Authority))).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await Invoke(host, filtered with { Cursor = first.NextCursor }, fixture.Authority with { ContinuityId = Guid.NewGuid() }))).Code);
    }

    [Fact]
    public async Task Filters_combine_actor_categories_kind_and_time_range()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await SeedAsync(fixture);
        using var host = await StartAsync(fixture);
        // Bounded to the seeded times, so the reads this test records are not listed.
        async Task<string[]> Actions(ListAuditEventsRequest request) =>
            [.. (await Invoke(host, request with { To = request.To ?? Start.AddHours(1) }, fixture.Authority)).Events.Select(x => x.Action)];

        Assert.Equal([AuditActions.GroupMemberAdded.Name, AuditActions.GroupCreated.Name],
            await Actions(new() { ActorId = fixture.Actor }));
        Assert.Equal([AuditActions.BuildPublished.Name], await Actions(new() { Categories = [AuditEventCategory.Processing] }));
        Assert.Equal([AuditActions.BuildPublished.Name, AuditActions.SessionCreated.Name],
            await Actions(new() { Categories = [AuditEventCategory.SignIn, AuditEventCategory.Processing] }));
        Assert.Equal([AuditActions.GroupMemberAdded.Name], await Actions(new() { From = Start.AddMinutes(3), To = Start.AddMinutes(4) }));
        Assert.Empty(await Actions(new() { ActorId = fixture.Actor, Categories = [AuditEventCategory.SignIn] }));
        // Settings changes leave out sign-ins, admissions and indexing; activity is the rest.
        Assert.Equal([AuditActions.GroupMemberAdded.Name, AuditActions.GroupCreated.Name], await Actions(new() { Kind = AuditEventKind.Change }));
        Assert.Equal([AuditActions.BuildPublished.Name, AuditActions.MembershipAdmitted.Name, AuditActions.SessionCreated.Name],
            await Actions(new() { Kind = AuditEventKind.Activity }));
        Assert.Empty(await Actions(new() { Kind = AuditEventKind.Change, Categories = [AuditEventCategory.Processing] }));
    }

    // The Settings overview's summary lists settings changes only and is not recorded as a read of the log.
    [Fact]
    public async Task Recent_changes_list_settings_changes_without_recording_a_read()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await SeedAsync(fixture);
        using var host = await StartAsync(fixture);

        var recent = await Invoke(host, new ListRecentAuditChangesRequest { Limit = 1 }, fixture.Authority);
        Assert.Equal([AuditActions.GroupMemberAdded.Name], recent.Events.Select(x => x.Action));
        Assert.Equal("Other person", Assert.Single(recent.Events[0].References).Object.Name);
        Assert.Equal([AuditActions.GroupMemberAdded.Name, AuditActions.GroupCreated.Name],
            (await Invoke(host, new ListRecentAuditChangesRequest(), fixture.Authority)).Events.Select(x => x.Action));
        await using (var db = fixture.TenantDb())
            Assert.False(await db.AuditEvents.AnyAsync(x => x.Action == AuditActions.AuditViewed.Name, Ct));
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await Invoke(host, new ListRecentAuditChangesRequest(), fixture.Authority with { ActorId = fixture.OtherActor }))).Code);
    }

    // AuditRead comes from the Administrator membership role or the AuditReader tenant role.
    [Fact]
    public async Task Members_read_the_log_only_with_the_audit_reader_role()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        using var host = await StartAsync(fixture);
        var member = fixture.Authority with { ActorId = fixture.OtherActor };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await Invoke(host, new ListAuditEventsRequest(), member))).Code);
        var group = await Invoke(host, new CreateGroupRequest { Name = "Auditors" }, fixture.Authority);
        var joined = await Invoke(host, new ChangeGroupMembersRequest { GroupId = group.GroupId, Add = [fixture.OtherActor], ExpectedRevision = group.Revision },
            fixture.Authority);
        await Invoke(host, new SetGroupRolesRequest { GroupId = group.GroupId, Roles = [AccessTenantRole.AuditReader], ExpectedRevision = joined.Revision },
            fixture.Authority);
        await Eventual.UntilAsync(async () =>
        {
            try { return (await Invoke(host, new ListAuditEventsRequest(), member)).Events.Count > 0; }
            catch (OperationFailure failure) when (failure.Code == FailureCode.PermissionDenied) { return false; }
        }, "the audit reader role to take effect");
    }

    [Fact]
    public async Task Network_addresses_are_returned_only_while_the_workspace_shows_them()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        await SeedAsync(fixture);
        using var host = await StartAsync(fixture);
        async Task<string?> Address() => (await Invoke(host, new ListAuditEventsRequest { Categories = [AuditEventCategory.SignIn] }, fixture.Authority))
            .Events.Single().NetworkAddress;

        Assert.Null(await Address());
        Assert.False((await Invoke(host, new GetTenantAccessRequest(), fixture.Authority)).ShowNetworkAddresses);
        var member = fixture.Authority with { ActorId = fixture.OtherActor };
        Assert.Null((await Invoke(host, new GetTenantAccessRequest(), member)).ShowNetworkAddresses);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await Invoke(host, new ChangeNetworkAddressesRequest { Show = true }, member))).Code);

        Assert.True((await Invoke(host, new ChangeNetworkAddressesRequest { Show = true }, fixture.Authority)).Show);
        Assert.Equal("203.0.113.7", await Address());
        Assert.True((await Invoke(host, new GetTenantAccessRequest(), fixture.Authority)).ShowNetworkAddresses);
        var change = Assert.Single((await Invoke(host, new ListAuditEventsRequest { From = DateTimeOffset.UtcNow.AddHours(-1), Kind = AuditEventKind.Change },
            fixture.Authority)).Events);
        Assert.Equal(AuditActions.NetworkAddressesChanged.Name, change.Action);
        Assert.True(JsonElement.DeepEquals(JsonElement.Parse("""{"from":"hidden","to":"shown"}"""), JsonElement.Parse(change.Detail!)));
        await Invoke(host, new ChangeNetworkAddressesRequest { Show = false }, fixture.Authority);
        Assert.Null(await Address());
    }

    // Workspace events of several sources and categories, one in another tenant and one installation event, at fixed times.
    private static async Task<List<(Guid Id, DateTimeOffset At)>> SeedAsync(IdentityFixture fixture)
    {
        await using (var tenant = fixture.TenantDb())
        {
            (await tenant.Memberships.SingleAsync(x => x.ActorId == fixture.Actor, Ct)).DisplayName = "Admin";
            (await tenant.Memberships.SingleAsync(x => x.ActorId == fixture.OtherActor, Ct)).DisplayName = "Other person";
            await tenant.SaveChangesAsync(Ct);
        }
        var audit = new AuditLog(TimeProvider.System);
        await using var db = fixture.SystemDb();
        var browser = AuditSource.Invocation(fixture.Authority);
        var signIn = AuditSource.SignIn(fixture.OtherActor, fixture.Tenant,
            new RequestOrigin { CorrelationId = Guid.NewGuid(), UserAgent = "Test browser", NetworkAddress = System.Net.IPAddress.Parse("203.0.113.7") });
        audit.Append(db, signIn, AuditActions.SessionCreated.For(AuditRef.Session(Guid.NewGuid())).WithTime(Start.AddMinutes(1)));
        audit.Append(db, signIn, AuditActions.MembershipAdmitted.For(AuditRef.Actor(fixture.OtherActor),
            new MembershipAdmittedDetail { Admission = MembershipAdmission.Created }).WithTime(Start.AddMinutes(2)));
        audit.Append(db, browser, AuditActions.GroupCreated.For(AuditRef.Group(fixture.Group, "Reviewers")).WithTime(Start.AddMinutes(2)));
        audit.Append(db, browser, AuditActions.GroupMemberAdded.For(AuditRef.Group(fixture.Group, "Reviewers"))
            .With(AuditReferenceRole.Member, AuditRef.Actor(fixture.OtherActor)).WithTime(Start.AddMinutes(3)));
        audit.Append(db, AuditSource.Worker(fixture.SystemActor, "indexing", fixture.Tenant),
            AuditActions.BuildPublished.For(AuditRef.Build(Guid.NewGuid()), new BuildPublishedDetail { Commit = new string('a', 40) }).WithTime(Start.AddMinutes(4)));
        audit.Append(db, AuditSource.Worker(fixture.SystemActor, "indexing", fixture.OtherTenant),
            AuditActions.BuildPublished.For(AuditRef.Build(Guid.NewGuid()), new BuildPublishedDetail { Commit = new string('a', 40) }).WithTime(Start.AddMinutes(5)));
        audit.Append(db, AuditSource.SignIn(fixture.Actor, fixture.Tenant, new RequestOrigin { CorrelationId = Guid.NewGuid() }),
            AuditActions.IdentityCreated.For(AuditRef.Actor(fixture.Actor)).WithTime(Start.AddMinutes(6)));
        await db.SaveChangesAsync(Ct);
        await using var reader = fixture.TenantDb();
        var rows = await reader.AuditEvents.Select(x => new { x.AuditEventId, x.CreatedAt }).ToListAsync(Ct);
        return [.. rows.Select(x => (x.AuditEventId, x.CreatedAt))];
    }

    private static async Task<TResponse> Invoke<TResponse>(IHost host, IOperation<TResponse> request, InvocationAuthority authority) =>
        await host.Services.GetRequiredService<OperationInvoker>().InvokeAsync(request, new TrustedInvocation(AccessTransport.TestSender(), authority), Ct);

    private static async Task<IHost> StartAsync(IdentityFixture fixture)
    {
        var host = await AccessTestHost.BuildAsync(fixture.Database, TestOperations.Gateway);
        await host.StartAsync(Ct);
        return host;
    }
}
