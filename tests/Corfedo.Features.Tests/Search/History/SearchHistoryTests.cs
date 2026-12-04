using Corfedo.Testing.Identity;
using Corfedo.Testing.Processes;
using System.Security.Cryptography;
using System.Data.Common;
using Corfedo.Contracts.Access;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Client.Transport;
using MessagePack;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Search;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Corfedo.Testing.Application.Execution;
using Corfedo.Features.Search.History;

namespace Corfedo.Features.Tests.Search.History;

[Trait("Category", "Integration")]
public sealed class SearchHistoryTests
{
    // Internal activity deduplicates identity selections; list/remove preserve case/result type/directory and distinguish omitted from empty includes.
    [Fact]
    public async Task Recording_deduplicates_canonical_scope_and_preserves_request_options()
    {
        await using var f = await IdentityFixture.CreateAsync(); await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register);
        var gateway = transport.LocalCatalog; var context = Guid.NewGuid();
        var request = new SearchHistoryInput { Query = "needle", CaseMode = CodeCaseMode.Yes, Scope = new()
        { RepositoryIds = [8, 4, 8], ContextIds = [context, context], ExcludedRepositoryIds = [12, 10], Directory = new() { RepositoryId = 4, Prefix = "src" } } };
        var first = await ApplyActivityAsync(f, transport, request, f.Authority, TestContext.Current.CancellationToken);
        var before = Assert.Single((await gateway.InvokeAsync(new ListSearchHistoryRequest(), f.Authority, TestContext.Current.CancellationToken)).Entries);
        var again = await ApplyActivityAsync(f, transport, request with { Scope = request.Scope with { RepositoryIds = [4, 8], ContextIds = [context], ExcludedRepositoryIds = [10, 12] } }, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(first.EntryId, again.EntryId);
        var after = Assert.Single((await gateway.InvokeAsync(new ListSearchHistoryRequest(), f.Authority, TestContext.Current.CancellationToken)).Entries);
        Assert.True(after.LastSubmittedAt >= before.LastSubmittedAt); Assert.Equal(new long[] { 4, 8 }, after.Scope.RepositoryIds);
        Assert.Equal(CodeCaseMode.Yes, after.CaseMode); Assert.Equal("src", after.Scope.Directory!.Prefix);
        var omitted = await ApplyActivityAsync(f, transport, new() { Query = "needle" }, f.Authority, TestContext.Current.CancellationToken);
        var empty = await ApplyActivityAsync(f, transport, new() { Query = "needle", Scope = new() { RepositoryIds = [] } }, f.Authority, TestContext.Current.CancellationToken);
        var paths = await ApplyActivityAsync(f, transport, new() { Query = "needle", ResultType = CodeResultType.Path }, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(4, new[] { first.EntryId, omitted.EntryId, empty.EntryId, paths.EntryId }.Distinct().Count());
        Assert.Equal(1, (await gateway.InvokeAsync(new RemoveSearchHistoryRequest { EntryId = first.EntryId!.Value }, f.Authority, TestContext.Current.CancellationToken)).Removed);
        Assert.Equal(0, (await gateway.InvokeAsync(new RemoveSearchHistoryRequest { EntryId = first.EntryId.Value }, f.Authority, TestContext.Current.CancellationToken)).Removed);
    }

    // Actor/tenant privacy holds for list/remove/clear; global opt-out hides only that actor's entries in every tenant at once, removes the other tenants' through the purge job, and disables recording without restoring old entries on opt-in.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Privacy_clear_and_global_opt_out_are_equivalent_over_both_transports(bool remote)
    {
        await using var f = await AccessTestData.AdministratorAsync(); var privateEntry = SeedEntry(f.Tenant, f.OtherActor, "private");
        await using (var db = f.SystemDb())
        { db.SearchHistoryEntries.Add(privateEntry); await db.SaveChangesAsync(TestContext.Current.CancellationToken); }
        await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register); var gateway = remote ? transport.RemoteCatalog : transport.LocalCatalog;
        await ApplyActivityAsync(f, transport, new() { Query = "first" }, f.Authority, TestContext.Current.CancellationToken);
        await ApplyActivityAsync(f, transport, new() { Query = "second" }, f.Authority with { TenantId = f.OtherTenant }, TestContext.Current.CancellationToken);
        Assert.Equal("first", Assert.Single((await gateway.InvokeAsync(new ListSearchHistoryRequest(), f.Authority, TestContext.Current.CancellationToken)).Entries).Query);
        Assert.Equal(0, (await gateway.InvokeAsync(new RemoveSearchHistoryRequest { EntryId = privateEntry.EntryId }, f.Authority, TestContext.Current.CancellationToken)).Removed);
        Assert.Equal(1, (await gateway.InvokeAsync(new ClearSearchHistoryRequest(), f.Authority, TestContext.Current.CancellationToken)).Removed);
        Assert.Single((await gateway.InvokeAsync(new ListSearchHistoryRequest(), f.Authority with { TenantId = f.OtherTenant }, TestContext.Current.CancellationToken)).Entries);
        await ApplyActivityAsync(f, transport, new() { Query = "third" }, f.Authority, TestContext.Current.CancellationToken);
        Assert.False((await gateway.InvokeAsync(new SetSearchHistoryPreferenceRequest { KeepSearchHistory = false }, f.Authority, TestContext.Current.CancellationToken)).KeepSearchHistory);
        Assert.Empty((await gateway.InvokeAsync(new ListSearchHistoryRequest(), f.Authority, TestContext.Current.CancellationToken)).Entries);
        Assert.Empty((await gateway.InvokeAsync(new ListSearchHistoryRequest(), f.Authority with { TenantId = f.OtherTenant }, TestContext.Current.CancellationToken)).Entries);
        Assert.Null((await ApplyActivityAsync(f, transport, new() { Query = "disabled" }, f.Authority, TestContext.Current.CancellationToken)).EntryId);
        await using (var db = f.TenantDb())
            Assert.Equal(privateEntry.EntryId, (await db.SearchHistoryEntries.IgnoreQueryFilters([Corfedo.Data.Context.CorfedoQueryFilters.ActorPrivacy]).SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).EntryId);
        Assert.True((await gateway.InvokeAsync(new SetSearchHistoryPreferenceRequest { KeepSearchHistory = true }, f.Authority, TestContext.Current.CancellationToken)).KeepSearchHistory);
        Assert.Empty((await gateway.InvokeAsync(new ListSearchHistoryRequest(), f.Authority, TestContext.Current.CancellationToken)).Entries);
    }

    // Concurrent recording under a full fixture collection never retains more than 100, and latest-20 ordering plus concurrent duplicate recording preserve a single identity.
    [Fact]
    public async Task Concurrent_recording_enforces_storage_and_list_bounds()
    {
        await using var f = await IdentityFixture.CreateAsync();
        await using (var db = f.TenantDb())
        { db.SearchHistoryEntries.AddRange(Enumerable.Range(0, 100).Select(i => SeedEntry(f.Tenant, f.Actor, "old" + i))); await db.SaveChangesAsync(TestContext.Current.CancellationToken); }
        await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register); var gateway = transport.LocalCatalog;
        await Task.WhenAll(ApplyActivityAsync(f, transport, new() { Query = "new1" }, f.Authority, TestContext.Current.CancellationToken).AsTask(),
            ApplyActivityAsync(f, transport, new() { Query = "new2" }, f.Authority, TestContext.Current.CancellationToken).AsTask());
        var duplicates = await Task.WhenAll(ApplyActivityAsync(f, transport, new() { Query = "same" }, f.Authority, TestContext.Current.CancellationToken).AsTask(),
            ApplyActivityAsync(f, transport, new() { Query = "same" }, f.Authority, TestContext.Current.CancellationToken).AsTask());
        Assert.Equal(duplicates[0].EntryId, duplicates[1].EntryId);
        await using var check = f.TenantDb(); Assert.Equal(100, await check.SearchHistoryEntries.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
        var page = await gateway.InvokeAsync(new ListSearchHistoryRequest(), f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(20, page.Entries.Count); Assert.Equal("same", page.Entries[0].Query);
        Assert.Equal(page.Entries.Select(x => x.LastSubmittedAt).OrderDescending(), page.Entries.Select(x => x.LastSubmittedAt));
    }

    // A tenant access transition blocks only new history in that tenant; listing, opt-out and another tenant's recording continue, and cancelled waiting work leaves no row.
    [Fact]
    public async Task Tenant_fence_does_not_serialize_history_reads_or_other_tenants()
    {
        await using var f = await IdentityFixture.CreateAsync(); await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register);
        var gateway = transport.LocalCatalog;
        await using var locked = f.TenantDb(); await using var transaction = await locked.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await locked.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM identity.tenant_access WHERE \"TenantId\" = {f.Tenant} FOR UPDATE", cancellationToken: TestContext.Current.CancellationToken);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Empty((await gateway.InvokeAsync(new ListSearchHistoryRequest(), f.Authority, timeout.Token)).Entries);
        Assert.NotNull((await ApplyActivityAsync(f, transport, new() { Query = "other" }, f.Authority with { TenantId = f.OtherTenant }, timeout.Token)).EntryId);
        Assert.False((await gateway.InvokeAsync(new SetSearchHistoryPreferenceRequest { KeepSearchHistory = false }, f.Authority, timeout.Token)).KeepSearchHistory);
        using var waiting = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await ApplyActivityAsync(f, transport, new() { Query = "blocked" }, f.Authority, waiting.Token));
        await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        await using var check = f.TenantDb(); Assert.Empty(await check.SearchHistoryEntries.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // Opt-out racing a recording leaves no retained history regardless of commit order, because both transitions serialize on the same actor row.
    [Fact]
    public async Task Opt_out_cannot_race_recording_into_retaining_history()
    {
        await using var f = await IdentityFixture.CreateAsync(); await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register);
        await Task.WhenAll(ApplyActivityAsync(f, transport, new() { Query = "racing" }, f.Authority, TestContext.Current.CancellationToken).AsTask(),
            transport.RemoteCatalog.InvokeAsync(new SetSearchHistoryPreferenceRequest { KeepSearchHistory = false }, f.Authority, TestContext.Current.CancellationToken).AsTask());
        var page = await transport.RemoteCatalog.InvokeAsync(new ListSearchHistoryRequest(), f.Authority, TestContext.Current.CancellationToken);
        Assert.False(page.KeepSearchHistory); Assert.Empty(page.Entries);
    }

    // Without a preference row, opt-out and a recording queued on the actor row in either order leave no stored entry in this workspace:
    // a recording that locks first is removed by the opt-out's commit, and one that locks second reads the opt-out's new preference.
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task Opt_out_without_a_preference_row_serializes_with_recording_in_either_order(bool recorderFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await IdentityFixture.CreateAsync(); await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register);
        await using (var db = f.SystemDb())
            Assert.False(await db.SearchHistoryPreferences.IgnoreQueryFilters().AnyAsync(ct));
        await using var held = f.SystemDb(); await using var hold = await held.Database.BeginTransactionAsync(ct);
        await held.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM identity.actors WHERE \"ActorId\" = {f.Actor} FOR UPDATE", ct);
        var stamp = await StampAsync(f, f.Authority);
        Task Record() => transport.Destination.InvokeSystemAsync(new RecordGatewayReadCompleted { Events = [Activity(new() { Query = "racing" }, f.Authority, stamp)] }, ct).AsTask();
        Task Disable() => transport.LocalCatalog.InvokeAsync(new SetSearchHistoryPreferenceRequest { KeepSearchHistory = false }, f.Authority, ct).AsTask();
        var first = recorderFirst ? Record() : Disable();
        await LockWaitersAsync(f, 1);
        var second = recorderFirst ? Disable() : Record();
        await LockWaitersAsync(f, 2);
        await hold.RollbackAsync(ct);
        await Task.WhenAll(first, second);

        await using var check = f.SystemDb();
        Assert.False(await check.SearchHistoryEntries.IgnoreQueryFilters().AnyAsync(x => x.TenantId == f.Tenant && x.ActorId == f.Actor, ct));
        var preference = await check.SearchHistoryPreferences.IgnoreQueryFilters().SingleAsync(x => x.ActorId == f.Actor, ct);
        Assert.False(preference.KeepSearchHistory); Assert.NotNull(preference.SearchHistoryClearedAt);
        var page = await transport.LocalCatalog.InvokeAsync(new ListSearchHistoryRequest(), f.Authority, ct);
        Assert.False(page.KeepSearchHistory); Assert.Empty(page.Entries);
    }

    // Removing a member keeps the member's history in the workspace; admitted again on the same membership, the member lists it.
    [Fact]
    public async Task A_readmitted_member_lists_history_from_before_removal()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await AccessTestData.AdministratorAsync(); await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register);
        var entry = (await ApplyActivityAsync(f, transport, new() { Query = "before removal" }, await MemberAsync(f, f.OtherActor), ct)).EntryId;
        Assert.NotNull(entry);
        await transport.Local.InvokeAsync(new RemoveMemberRequest { ActorId = f.OtherActor, ExpectedAccessRevision = 1 }, f.Authority, ct);
        await using (var db = f.SystemDb())
            Assert.True(await db.SearchHistoryEntries.IgnoreQueryFilters().AnyAsync(x => x.EntryId == entry, ct));

        var readmitted = await MemberAsync(f, f.OtherActor);
        Assert.Equal(AccessAdmission.Admitted, (await transport.Destination.InvokeAsync(new AdmitMembershipRequest(), AccessTransport.IssuerCompletion(readmitted), ct)).Admission);
        Assert.Equal(entry, Assert.Single((await transport.LocalCatalog.InvokeAsync(new ListSearchHistoryRequest(), readmitted, ct)).Entries).EntryId);
    }

    // A search admitted before the member's removal records nothing after a quick rejoin, while one admitted in the new access episode
    // records as usual.
    [Fact]
    public async Task A_search_admitted_before_a_removal_is_not_recorded_after_the_member_rejoins()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await AccessTestData.AdministratorAsync(); await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register);
        var before = await StampAsync(f, await MemberAsync(f, f.OtherActor));
        await transport.Local.InvokeAsync(new RemoveMemberRequest { ActorId = f.OtherActor, ExpectedAccessRevision = 1 }, f.Authority, ct);
        var readmitted = await MemberAsync(f, f.OtherActor);
        Assert.Equal(AccessAdmission.Admitted, (await transport.Destination.InvokeAsync(new AdmitMembershipRequest(), AccessTransport.IssuerCompletion(readmitted), ct)).Admission);

        await transport.Destination.InvokeSystemAsync(new RecordGatewayReadCompleted
            { Events = [Activity(new() { Query = "admitted before removal" }, readmitted, before)] }, ct);
        Assert.Empty((await transport.LocalCatalog.InvokeAsync(new ListSearchHistoryRequest(), readmitted, ct)).Entries);
        await ApplyActivityAsync(f, transport, new() { Query = "admitted after rejoining" }, readmitted, ct);
        Assert.Equal("admitted after rejoining",
            Assert.Single((await transport.LocalCatalog.InvokeAsync(new ListSearchHistoryRequest(), readmitted, ct)).Entries).Query);
    }

    // A directory that deactivates its user withholds the member's access while the membership stays active; a search queued before
    // that is not recorded, even in the same access episode.
    [Fact]
    public async Task A_search_queued_before_a_directory_deactivation_is_not_recorded()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await AccessTestData.AdministratorAsync(); await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register);
        var member = await MemberAsync(f, f.OtherActor);
        var stamp = await StampAsync(f, member);
        await using (var db = f.SystemDb())
        {
            var connection = f.AddConnection(db, f.Tenant, "https://directory.example.test", allowed: true, name: "Okta");
            var directory = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            db.ScimDirectories.Add(new()
            {
                TenantId = f.Tenant, DirectoryId = directory, ConnectionId = connection, Preset = SignInTemplate.Okta, State = ScimDirectoryState.Syncing,
                Issuer = "https://directory.example.test", SubjectMapping = SignInSubjectMapping.Subject, CreatedAt = now, CreatedByActorId = f.Actor,
                ProvenAt = now, ProvenByActorId = f.Actor, ProvenIdentityRevision = 1, ProvenUserId = Guid.NewGuid()
            });
            db.ScimDirectoryUsers.Add(new()
            {
                TenantId = f.Tenant, DirectoryId = directory, UserId = Guid.CreateVersion7(), UserName = "other", UserNameKey = "other", ExternalId = "other",
                Subject = "other", Active = false, ActorId = f.OtherActor, CreatedAt = now, UpdatedAt = now
            });
            (await db.Memberships.IgnoreQueryFilters().SingleAsync(x => x.TenantId == f.Tenant && x.ActorId == f.OtherActor, ct)).SourceDirectoryId = directory;
            await db.SaveChangesAsync(ct);
        }
        Assert.Equal(stamp, await StampAsync(f, member));

        await transport.Destination.InvokeSystemAsync(new RecordGatewayReadCompleted { Events = [Activity(new() { Query = "queued" }, member, stamp)] }, ct);
        await using var check = f.SystemDb();
        Assert.False(await check.SearchHistoryEntries.IgnoreQueryFilters().AnyAsync(x => x.TenantId == f.Tenant && x.ActorId == f.OtherActor, ct));
    }

    // Turning history off removes this workspace's entries in its commit and requests the purge job; the other workspaces'
    // entries go when the job runs. The purge removes only entries submitted up to the change, so it keeps history recorded after
    // the actor turns it on again.
    [Fact]
    public async Task Opt_out_purges_this_workspace_in_its_commit_and_other_workspaces_up_to_the_change_through_the_job()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await IdentityFixture.CreateAsync(); await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register);
        var other = f.Authority with { TenantId = f.OtherTenant };
        await ApplyActivityAsync(f, transport, new() { Query = "here" }, f.Authority, ct);
        await ApplyActivityAsync(f, transport, new() { Query = "there" }, other, ct);

        await transport.LocalCatalog.InvokeAsync(new SetSearchHistoryPreferenceRequest { KeepSearchHistory = false }, f.Authority, ct);
        await using (var db = f.SystemDb())
            Assert.False(await db.SearchHistoryEntries.IgnoreQueryFilters().AnyAsync(x => x.TenantId == f.Tenant && x.ActorId == f.Actor, ct));
        await Eventual.UntilAsync(async () =>
        {
            await using var db = f.SystemDb();
            return !await db.SearchHistoryEntries.IgnoreQueryFilters().AnyAsync(x => x.ActorId == f.Actor, ct);
        }, "history purge in the other workspace");
        DateTimeOffset disabledAt;
        await using (var db = f.SystemDb())
            disabledAt = await db.Database.SqlQuery<DateTimeOffset>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);

        await transport.LocalCatalog.InvokeAsync(new SetSearchHistoryPreferenceRequest { KeepSearchHistory = true }, f.Authority, ct);
        await ApplyActivityAsync(f, transport, new() { Query = "later" }, other, ct);
        await transport.Destination.InvokeSystemAsync(new PurgeSearchHistory { ActorId = f.Actor, DisabledAt = disabledAt }, cancellationToken: ct);
        Assert.Equal("later", Assert.Single((await transport.LocalCatalog.InvokeAsync(new ListSearchHistoryRequest(), other, ct)).Entries).Query);
    }

    // Turning history off hides the actor's entries in every workspace at once, before the purge job runs. A row lock holds the
    // purge back, as a job that has not run would: the entry stays stored and hidden, also after history is turned on again, and entries
    // recorded later show.
    [Fact]
    public async Task Opt_out_hides_other_workspaces_before_the_purge_and_after_history_is_turned_on_again()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var f = await IdentityFixture.CreateAsync(); await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register);
        var other = f.Authority with { TenantId = f.OtherTenant };
        var old = (await ApplyActivityAsync(f, transport, new() { Query = "there" }, other, ct)).EntryId!.Value;
        await using var held = f.SystemDb(); await using var hold = await held.Database.BeginTransactionAsync(ct);
        await held.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM catalog.search_history WHERE \"EntryId\" = {old} FOR UPDATE", ct);

        await transport.LocalCatalog.InvokeAsync(new SetSearchHistoryPreferenceRequest { KeepSearchHistory = false }, f.Authority, ct);
        Assert.Empty((await transport.LocalCatalog.InvokeAsync(new ListSearchHistoryRequest(), other, ct)).Entries);
        await transport.LocalCatalog.InvokeAsync(new SetSearchHistoryPreferenceRequest { KeepSearchHistory = true }, f.Authority, ct);
        Assert.Empty((await transport.LocalCatalog.InvokeAsync(new ListSearchHistoryRequest(), other, ct)).Entries);
        await ApplyActivityAsync(f, transport, new() { Query = "later" }, other, ct);
        Assert.Equal("later", Assert.Single((await transport.LocalCatalog.InvokeAsync(new ListSearchHistoryRequest(), other, ct)).Entries).Query);
        Assert.True(await held.SearchHistoryEntries.IgnoreQueryFilters().AnyAsync(x => x.EntryId == old, ct));

        await hold.RollbackAsync(ct);
        await Eventual.UntilAsync(async () =>
        {
            await using var db = f.SystemDb();
            return !await db.SearchHistoryEntries.IgnoreQueryFilters().AnyAsync(x => x.EntryId == old, ct);
        }, "history purge of the hidden entry");
    }

    // A controlled failure after the preference update but before its purge rolls both effects back, preserving enabled recording and entries in every tenant.
    [Fact]
    public async Task Opt_out_preference_and_cross_tenant_purge_are_one_commit()
    {
        await using var f = await IdentityFixture.CreateAsync(); var failure = new PurgeFailure();
        var connection = await f.Database.CreateRuntimeConnectionAsync();
        await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register, connectionOverride: connection, interceptor: failure);
        await ApplyActivityAsync(f, transport, new() { Query = "tenant-a" }, f.Authority, TestContext.Current.CancellationToken);
        await ApplyActivityAsync(f, transport, new() { Query = "tenant-b" }, f.Authority with { TenantId = f.OtherTenant }, TestContext.Current.CancellationToken);
        failure.Armed = true;
        await InvocationFailures.InternalAsync<InvalidOperationException>(async () =>
            await transport.LocalCatalog.InvokeAsync(new SetSearchHistoryPreferenceRequest { KeepSearchHistory = false }, f.Authority, TestContext.Current.CancellationToken));
        Assert.True(failure.Observed);
        var first = await transport.LocalCatalog.InvokeAsync(new ListSearchHistoryRequest(), f.Authority, TestContext.Current.CancellationToken);
        var second = await transport.LocalCatalog.InvokeAsync(new ListSearchHistoryRequest(), f.Authority with { TenantId = f.OtherTenant }, TestContext.Current.CancellationToken);
        Assert.True(first.KeepSearchHistory); Assert.True(second.KeepSearchHistory);
        Assert.Single(first.Entries); Assert.Single(second.Entries);
    }

    // Maximum query and scope inputs in twenty controlled history rows round-trip over authenticated gRPC without truncating the latest-20 response.
    [Fact]
    public async Task Full_bounded_history_page_fits_platform_transport()
    {
        await using var f = await IdentityFixture.CreateAsync();
        var query = string.Join(' ', Enumerable.Repeat(new string('界', 4095), 4));
        var ids = Enumerable.Range(1, 10000).Select(x => long.MaxValue - x).ToArray();
        var excluded = ids.Select(x => x - 10000).ToArray();
        await using (var db = f.TenantDb())
        {
            db.SearchHistoryEntries.AddRange(Enumerable.Range(0, 20).Select(_ =>
            { var row = SeedEntry(f.Tenant, f.Actor, query); row.Scope = new() { RepositoryIds = ids, ExcludedRepositoryIds = excluded }; return row; }));
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register);
        var page = await transport.RemoteCatalog.InvokeAsync(new ListSearchHistoryRequest(), f.Authority, TestContext.Current.CancellationToken);
        Assert.InRange(MessagePackSerializer.Serialize(page, WireSerializer.Options, TestContext.Current.CancellationToken).Length, 4 * 1024 * 1024 + 1, OperationMessages.MaximumBytes);
        Assert.Equal(20, page.Entries.Count); Assert.All(page.Entries, x =>
        { Assert.Equal(query, x.Query); Assert.Equal(ids, x.Scope.RepositoryIds); Assert.Equal(excluded, x.Scope.ExcludedRepositoryIds); });
    }

    // Invalid internal history intent and cancelled batches do not write; disabled actors cannot list private history.
    [Fact]
    public async Task Invalid_cancelled_and_revoked_commands_do_not_record()
    {
        await using var f = await IdentityFixture.CreateAsync(); await using var transport = await AccessTransport.StartAsync(f, TestOperations.Register);
        var gateway = transport.LocalCatalog;
        foreach (var request in new SearchHistoryInput[]
        {
            new() { Query = "(" }, new() { Query = "needle", CaseMode = (CodeCaseMode)77 }, new() { Query = null! },
            new() { Query = "needle", Scope = new() { RepositoryIds = [0] } },
            new() { Query = "needle", Scope = new() { RepositoryIds = Enumerable.Range(1, 10001).Select(x => (long)x).ToArray() } },
            new() { Query = "needle", Scope = new() { ContextIds = Enumerable.Range(0, 33).Select(_ => Guid.NewGuid()).ToArray() } },
            new() { Query = "needle", Scope = new() { Directory = new() { RepositoryId = 1, Prefix = "../src" } } }
        })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await ApplyActivityAsync(f, transport, request, f.Authority, TestContext.Current.CancellationToken))).Code);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await ApplyActivityAsync(f, transport, new() { Query = "cancelled" }, f.Authority, cancelled.Token));
        await using (var db = f.TenantDb()) Assert.Empty(await db.SearchHistoryEntries.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
        await using (var db = f.SystemDb())
        { (await db.Actors.SingleAsync(x => x.ActorId == f.Actor, cancellationToken: TestContext.Current.CancellationToken)).State = Corfedo.Data.Entities.Identity.ActorState.Disabled; await db.SaveChangesAsync(TestContext.Current.CancellationToken); }
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(new ListSearchHistoryRequest(), f.Authority, TestContext.Current.CancellationToken))).Code);
    }

    private static async Task LockWaitersAsync(IdentityFixture f, int count) => await Eventual.UntilAsync(async () =>
    {
        await using var db = f.SystemDb();
        return await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'")
            .SingleAsync() >= count;
    }, $"{count} waiters on the actor row");

    // A browser caller of the workspace with a new session, which records the membership's credential revision as authentication does.
    private static async Task<InvocationAuthority> MemberAsync(IdentityFixture f, Guid actor)
    {
        var session = Guid.NewGuid();
        await using var db = f.SystemDb();
        var revision = await db.Memberships.IgnoreQueryFilters().Where(x => x.TenantId == f.Tenant && x.ActorId == actor)
            .Select(x => (long?)x.CredentialRevision).SingleOrDefaultAsync();
        db.AuthenticationSessions.Add(new() { SessionId = session, ActorId = actor, ConnectionId = f.Connection, TenantId = f.Tenant, ActorSecurityRevision = 1,
            IdentityRevision = 1, CredentialRevision = revision, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddHours(1), AdmissionClaims = [] });
        await db.SaveChangesAsync();
        return f.Authority with { ActorId = actor, ContinuityId = session, Provenance = f.Authority.Provenance with { CredentialReference = session } };
    }

    // Controlled internal activity supplies already-admitted browser provenance; management transport remains the behavior under test here.
    private static async ValueTask<Recorded> ApplyActivityAsync(IdentityFixture f, AccessTransport transport, SearchHistoryInput input,
        InvocationAuthority authority, CancellationToken cancellationToken = default)
    {
        await transport.Destination.InvokeSystemAsync(new RecordGatewayReadCompleted { Events = [Activity(input, authority, await StampAsync(f, authority))] },
            cancellationToken: cancellationToken);
        var page = await transport.LocalCatalog.InvokeAsync(new ListSearchHistoryRequest(), authority, cancellationToken);
        return new() { EntryId = page.KeepSearchHistory ? page.Entries.FirstOrDefault()?.EntryId : null };
    }
    private sealed record Recorded { public Guid? EntryId { get; init; } }
    // The member's current access episode, as the Gateway's authorization snapshot reads it at a search's admission.
    internal static async Task<AccessStamp> StampAsync(IdentityFixture f, InvocationAuthority authority)
    {
        await using var db = f.SystemDb();
        return new()
        {
            TenantId = authority.TenantId, ActorId = authority.ActorId,
            MemberRevision = await db.Memberships.IgnoreQueryFilters().Where(x => x.TenantId == authority.TenantId && x.ActorId == authority.ActorId)
                .Select(x => x.CredentialRevision).SingleAsync(),
            SecurityRevision = await db.Actors.IgnoreQueryFilters().Where(x => x.ActorId == authority.ActorId).Select(x => x.SecurityRevision).SingleAsync()
        };
    }

    internal static GatewayReadCompleted Activity(SearchHistoryInput input, InvocationAuthority authority, AccessStamp access) => new()
    {
        Kind = GatewayReadCompletedKind.Search, ActorId = authority.ActorId, TenantId = authority.TenantId, Access = access, Provenance = authority.Provenance with { Channel = InvocationChannel.Browser }, Search = input,
        FirstPage = true, Preview = false, History = SearchHistoryRecording.ExplicitSubmission,
        Outcome = GatewayReadCompletedOutcome.Success, ResultCount = 1, Duration = TimeSpan.FromMilliseconds(1)
    };

    private static SearchHistoryEntry SeedEntry(Guid tenant, Guid actor, string query) => new()
    { TenantId = tenant, ActorId = actor, EntryId = Guid.NewGuid(), Query = query, CanonicalHash = RandomNumberGenerator.GetBytes(32), LastSubmittedAt = DateTimeOffset.UtcNow.AddHours(-1) };

    private sealed class PurgeFailure : DbCommandInterceptor
    {
        public bool Armed { get; set; }
        public bool Observed { get; private set; }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData data,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Armed && command.CommandText.Contains("DELETE FROM catalog.search_history", StringComparison.Ordinal))
            { Armed = false; Observed = true; throw new InvalidOperationException("Controlled history purge failure."); }
            return base.NonQueryExecutingAsync(command, data, result, cancellationToken);
        }
    }
}
