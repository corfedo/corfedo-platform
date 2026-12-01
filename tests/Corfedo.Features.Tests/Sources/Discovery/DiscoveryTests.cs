using Corfedo.Testing.Postgres;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Sources;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Sources.Forge;
using Microsoft.AspNetCore.Http;
using Corfedo.Work;
using Corfedo.Testing.Audit;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Features.Tests.Sources.Discovery;

[Trait("Category", "Integration")]
public sealed class DiscoveryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<SyncActivitySnapshot> RequestAsync(ForgeTestFixture fixture, DiscoveryRuleSnapshot rule, bool remote = false) =>
        (await fixture.Gateway(remote).InvokeAsync(new RequestForgeSyncRequest { ForgeConnectionId = rule.ForgeConnectionId, Kind = SourceSyncKind.Discovery,
            RuleId = rule.RuleId }, fixture.Identity.Authority, Ct)).Run;

    private static async Task<SyncActivitySnapshot> RunAsync(ForgeTestFixture fixture, Guid runId) =>
        (await fixture.Gateway(false).InvokeAsync(new GetSyncActivityRequest { RunId = runId }, fixture.Identity.Authority, Ct)).Run;

    // New configurations store the default settings and their hash; workspace values are not configuration values.
    [Fact]
    public async Task Discovered_configurations_store_the_default_settings_hash()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        await using (var settings = fixture.Identity.TenantDb())
        {
            settings.TenantSettings.Add(new() { TenantId = fixture.Identity.Tenant, MaskCredentials = false });
            await settings.SaveChangesAsync(Ct);
        }
        var rule = await fixture.CreateRuleAsync(false);
        fixture.Pages[1] = new() { Repositories = [ForgeTestFixture.Repository(1)], HasMore = false };
        await RequestAsync(fixture, rule);
        Assert.Equal(1, await fixture.SynchronizeAsync(rule.ForgeConnectionId));
        await using var db = fixture.Identity.TenantDb();
        var configuration = await db.RepositoryIndexConfigurations.SingleAsync(Ct);
        Assert.Equal(Corfedo.Features.Repositories.BuildInputs.Settings(Corfedo.Features.Sources.Discovery.DiscoveryPages.DefaultSettings()),
            configuration.SettingsHash);
    }

    [Fact]
    public async Task Worker_pages_commit_canonical_repositories_configuration_links_and_progress()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register, observeSessions: true);
        var rule = await fixture.CreateRuleAsync(false);
        fixture.Pages[1] = new() { Repositories = Enumerable.Range(1, 100).Select(i => ForgeTestFixture.Repository(i)).ToArray(), HasMore = true };
        fixture.Pages[2] = new() { Repositories = [ForgeTestFixture.Repository(101)], HasMore = false };
        var requested = await RequestAsync(fixture, rule, false);
        Assert.Equal((SourceSyncStatus.Active, SourceSyncTrigger.Manual, fixture.Identity.Actor), (requested.Status, requested.Trigger, requested.RequestedBy));
        // A second request joins the active run.
        Assert.Equal(requested.RunId, (await RequestAsync(fixture, rule)).RunId);
        Assert.Equal(1, await fixture.SynchronizeAsync(rule.ForgeConnectionId));
        var run = await RunAsync(fixture, requested.RunId);
        Assert.Equal((SourceSyncStatus.Completed, 3, 101, 101, 101), (run.Status, run.NextPage, run.RepositoriesSeen, run.RepositoriesSelected, run.RepositoriesAdded));
        // The rule counts the linked repositories that were never indexed.
        Assert.Equivalent(rule with { NeverIndexedRepositories = 101 },
            Assert.Single((await fixture.Gateway(false).InvokeAsync(new ListDiscoveryRulesRequest(), fixture.Identity.Authority, Ct)).Rules));
        await using var db = fixture.Identity.TenantDb();
        Assert.Equal(101, await db.Repositories.CountAsync(Ct)); Assert.Equal(101, await db.RepositoryConnections.CountAsync(Ct));
        Assert.Equal(101, await db.DiscoveryLinks.CountAsync(Ct)); Assert.Equal(101, await db.RepositoryIndexConfigurations.CountAsync(Ct));
        Assert.All(await db.Repositories.ToArrayAsync(Ct), x => { Assert.True(x.RepositoryId > 0); Assert.Equal(0, x.DesiredGeneration); });
        var settings = (await db.RepositoryIndexConfigurations.FirstAsync(Ct)).Settings;
        // Repositories start without overrides; directories that commonly hold committed source stay indexed.
        Assert.Empty(settings.ExcludeOverrides); Assert.Empty(settings.IncludeOverrides);
        var policy = Corfedo.Features.Repositories.BuildInputs.Policy;
        Assert.Equal((21, 38), (policy.BaseExcludes.Count, policy.StoredPatterns.Count));
        Assert.DoesNotContain("**/build/**", policy.BaseExcludes); Assert.DoesNotContain("**/bin/**", policy.BaseExcludes);
        Assert.Equal(8 * 1024 * 1024, settings.MaxFileBytes);
        // Worker pages are audited by the system actor; the request by the member.
        var pages = await db.AuditEvents.Where(x => x.Action == "discovery.page.accepted").ToArrayAsync(Ct);
        Assert.Equal(2, pages.Length); Assert.All(pages, x => Assert.NotEqual(fixture.Identity.Actor, x.ActorId));
        Assert.Equal(2, await db.AuditEvents.CountAsync(x => x.Action == "forge.sync.requested" && x.ActorId == fixture.Identity.Actor, Ct));
        Assert.All(fixture.Observation.ConnectionsDuringProviderCall, x => Assert.Equal(0, x));
        // A request after the run finished starts the rule's next run.
        var next = await RequestAsync(fixture, rule);
        Assert.NotEqual(requested.RunId, next.RunId);
        await using var foreign = fixture.Identity.TenantDb(fixture.Identity.OtherTenant);
        Assert.Empty(await foreign.DiscoveryRules.ToArrayAsync(Ct)); Assert.Empty(await foreign.DiscoveryRuns.ToArrayAsync(Ct)); Assert.Empty(await foreign.DiscoveryLinks.ToArrayAsync(Ct));
    }

    [Fact]
    public async Task Repeated_discovery_and_multiple_connections_preserve_identity_configuration_and_deletion_fences()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var gateway = fixture.Gateway(false);
        var rule = await fixture.CreateRuleAsync(); await fixture.DiscoverAsync(rule);
        await using var db = fixture.Identity.TenantDb(); var original = await db.Repositories.SingleAsync(Ct);
        Assert.Equal("R_42", original.ExternalGlobalId);
        var configuration = (await gateway.InvokeAsync(new GetIndexConfigurationRequest { RepositoryId = original.RepositoryId }, fixture.Identity.Authority, Ct)).Configuration;
        await gateway.InvokeAsync(new UpdateIndexConfigurationRequest { RepositoryId = original.RepositoryId, ExpectedRevision = 1,
            RefSelector = "refs/heads/main", Settings = configuration.Settings }, fixture.Identity.Authority, Ct);
        // The global ID is stored as the forge returns it, so a reissued node ID replaces the stored one.
        fixture.Pages[1] = new() { Repositories = [ForgeTestFixture.Repository(42, "corfedo/renamed") with { GlobalId = "R_kgDO42" }], HasMore = false };
        await fixture.DiscoverAsync(await fixture.CreateRuleAsync());
        db.ChangeTracker.Clear(); var renamed = await db.Repositories.SingleAsync(Ct);
        Assert.Equal(original.RepositoryId, renamed.RepositoryId); Assert.Equal(("corfedo/renamed", "R_kgDO42"), (renamed.CurrentName, renamed.ExternalGlobalId));
        Assert.Equal(2, await db.RepositoryConnections.CountAsync(Ct)); Assert.Equal(2, await db.DiscoveryLinks.CountAsync(Ct));
        Assert.Equal("refs/heads/main", (await db.RepositoryIndexConfigurations.SingleAsync(Ct)).RefSelector);
        renamed.Lifecycle = RepositoryLifecycle.Deleting; renamed.IndexingEnabled = false; await db.SaveChangesAsync(Ct);
        Assert.Equal(0, (await fixture.DiscoverAsync(rule)).RepositoriesSelected); db.ChangeTracker.Clear();
        Assert.Equal(RepositoryLifecycle.Deleting, (await db.Repositories.SingleAsync(Ct)).Lifecycle);
        Assert.False((await db.Repositories.SingleAsync(Ct)).IndexingEnabled);
    }

    [Fact]
    public async Task Owner_and_archive_selection_is_explicit_and_discovery_absence_does_not_delete_repositories()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var rule = await fixture.CreateRuleAsync(owner: "CORFEDO");
        fixture.Pages[1] = new() { Repositories = [ForgeTestFixture.Repository(1), ForgeTestFixture.Repository(2, archived: true),
            ForgeTestFixture.Repository(3, disabled: true), ForgeTestFixture.Repository(4, "another/repo")], HasMore = false };
        var result = await fixture.DiscoverAsync(rule);
        Assert.Equal(4, result.RepositoriesSeen); Assert.Equal(1, result.RepositoriesSelected); Assert.Equal("corfedo", rule.Owner);
        fixture.Pages[1] = new() { Repositories = [], HasMore = false };
        Assert.Equal(1, (await fixture.DiscoverAsync(rule)).RepositoriesNoLongerMatched);
        await using var db = fixture.Identity.TenantDb(); Assert.Equal(RepositoryLifecycle.Active, (await db.Repositories.SingleAsync(Ct)).Lifecycle);
        Assert.True((await db.RepositoryConnections.SingleAsync(Ct)).Eligible);
    }

    [Fact]
    public async Task Name_patterns_persist_and_filter_preview_and_discovery_alike()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var gateway = fixture.Gateway(true);
        var connection = (await gateway.InvokeAsync(fixture.Input(), fixture.Identity.Authority, Ct)).Connection;
        var save = new SaveDiscoveryRuleRequest { ForgeConnectionId = connection.ForgeConnectionId, Name = "Patterns", Owner = "corfedo",
            Include = ["corfedo/corfedo-*", " CORFEDO/CORFEDO-* "], Exclude = ["*-search"] };
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(
            save with { Include = ["corfedo/\\x"] }, fixture.Identity.Authority, Ct))).Code);
        var rule = (await gateway.InvokeAsync(save, fixture.Identity.Authority, Ct)).Rule;
        Assert.Equal(["corfedo/corfedo-*"], rule.Include); Assert.Equal(["*-search"], rule.Exclude);
        Assert.Equivalent(rule, Assert.Single((await gateway.InvokeAsync(new ListDiscoveryRulesRequest(), fixture.Identity.Authority, Ct)).Rules));
        fixture.Pages[1] = new() { HasMore = false, Repositories = [ForgeTestFixture.Repository(1, "corfedo/corfedo-platform"),
            ForgeTestFixture.Repository(2, "corfedo/corfedo-search"), ForgeTestFixture.Repository(3, "corfedo/website"), ForgeTestFixture.Repository(4, "other/corfedo-cli")] };
        var preview = await gateway.InvokeAsync(new PreviewDiscoveryRuleRequest { ForgeConnectionId = connection.ForgeConnectionId, Owner = rule.Owner,
            Include = rule.Include, Exclude = rule.Exclude }, fixture.Identity.Authority, Ct);
        Assert.Equal(["corfedo/corfedo-platform"], preview.Repositories.Select(x => x.Name));
        var run = await fixture.DiscoverAsync(rule);
        Assert.Equal((4, 1), (run.RepositoriesSeen, run.RepositoriesSelected));
        await using var db = fixture.Identity.TenantDb();
        Assert.Equal("corfedo/corfedo-platform", (await db.Repositories.SingleAsync(Ct)).CurrentName);
        var changed = (await gateway.InvokeAsync(save with { RuleId = rule.RuleId, ExpectedRevision = rule.Revision, Include = [], Exclude = null },
            fixture.Identity.Authority, Ct)).Rule;
        Assert.Equal((rule.Revision + 1, 0, 0), (changed.Revision, changed.Include.Count, changed.Exclude.Count));
        Assert.Equal([
                ("discovery.rule.created", """{"enabled":true,"excludePatterns":1,"includeArchived":false,"includePatterns":1,"indexAutomatically":false,"owner":"corfedo"}"""),
                ("discovery.rule.changed", """{"excludeChanged":true,"includeChanged":true}""")],
            (await db.AuditEvents.Where(x => x.Action.StartsWith("discovery.rule.")).OrderBy(x => x.CreatedAt).Select(x => new { x.Action, x.Detail }).ToArrayAsync(Ct))
                .Select(x => (x.Action, AuditJson.Canonical(x.Detail))));
    }

    // A slice commits a page only under the authority it planned with. A rule or connection change ends the run; a schedule
    // change keeps it, and a disabled connection keeps it waiting.
    [Theory]
    [InlineData("connection", SourceSyncStatus.Cancelled)] [InlineData("rule", SourceSyncStatus.Cancelled)]
    [InlineData("schedule", SourceSyncStatus.Completed)] [InlineData("disable", SourceSyncStatus.Active)]
    public async Task Authority_changes_during_a_page_fetch_prevent_its_catalogue_writes(string change, SourceSyncStatus final)
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register, observeSessions: true); var gateway = fixture.Gateway(true);
        var rule = await fixture.CreateRuleAsync(); var requested = await RequestAsync(fixture, rule);
        fixture.DuringPageCall = async () =>
        {
            fixture.DuringPageCall = null;
            var connection = (await gateway.InvokeAsync(new GetForgeConnectionRequest { ForgeConnectionId = rule.ForgeConnectionId }, fixture.Identity.Authority)).Connection;
            if (change == "schedule")
                await gateway.InvokeAsync(new SaveForgeConnectionSyncRequest { ForgeConnectionId = rule.ForgeConnectionId, ExpectedRevision = connection.Revision,
                    ChangeCheckMinutes = 60, DiscoveryMinutes = 1440 }, fixture.Identity.Authority);
            if (change == "disable")
                await gateway.InvokeAsync(fixture.Input() with { ForgeConnectionId = rule.ForgeConnectionId, ExpectedRevision = connection.Revision,
                    Credential = null, Enabled = false }, fixture.Identity.Authority);
            await using var db = fixture.Identity.TenantDb();
            if (change == "connection") (await db.ForgeConnections.SingleAsync()).Revision++;
            if (change == "rule") (await db.DiscoveryRules.SingleAsync()).Revision++;
            await db.SaveChangesAsync();
        };
        Assert.Equal(JobResultKind.Completed, (await fixture.RunSyncSliceAsync(rule.ForgeConnectionId)).Kind);
        await using (var check = fixture.Identity.TenantDb())
        {
            Assert.Equal(1, (await check.DiscoveryRuns.SingleAsync(x => x.RunId == requested.RunId, Ct)).NextPage);
            Assert.Empty(await check.Repositories.ToArrayAsync(Ct));
        }
        await fixture.SynchronizeAsync(rule.ForgeConnectionId);
        Assert.Equal(final, (await RunAsync(fixture, requested.RunId)).Status);
        if (change == "schedule")
        {
            await using var audit = fixture.Identity.TenantDb();
            Assert.Equal("""{"changeCheckMinutes":{"from":15,"to":60},"discoveryMinutes":{"from":360,"to":1440}}""",
                AuditJson.Canonical((await audit.AuditEvents.SingleAsync(x => x.Action == "forge.sync.changed", Ct)).Detail));
        }
        Assert.All(fixture.Observation.ConnectionsDuringProviderCall, x => Assert.Equal(0, x));
    }

    // Two slices of the same run fetch the same page; the run's next page lets only one of them commit it.
    [Fact]
    public async Task Concurrent_slices_commit_a_page_once_with_one_audit()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var rule = await fixture.CreateRuleAsync();
        await RequestAsync(fixture, rule);
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var count = 0;
        fixture.DuringPageCall = async () => { if (Interlocked.Increment(ref count) == 2) both.TrySetResult(); await both.Task.WaitAsync(TimeSpan.FromSeconds(15)); };
        await Task.WhenAll(fixture.RunSliceOperationAsync(rule.ForgeConnectionId), fixture.RunSliceOperationAsync(rule.ForgeConnectionId));
        await using var db = fixture.Identity.TenantDb(); Assert.Single(await db.Repositories.ToArrayAsync(Ct));
        Assert.Single(await db.AuditEvents.Where(x => x.Action == "discovery.page.accepted").ToArrayAsync(Ct));
    }

    // A transient provider failure keeps the run and its page, records the failure and waits: an unreachable forge on the connection,
    // a rate limit the forge reported on the run, shown as its wait. The job completes instead of retrying. A manual request ends the wait.
    [Theory]
    [InlineData(503, SourceErrorCategory.Unreachable)] [InlineData(429, SourceErrorCategory.RateLimited)]
    public async Task Transient_failure_waits_without_consuming_a_retry_or_skipping_a_page(int status, SourceErrorCategory category)
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var rule = await fixture.CreateRuleAsync();
        var requested = await RequestAsync(fixture, rule);
        fixture.ProviderStatus = status;
        Assert.Equal(JobResultKind.Completed, (await fixture.RunSyncSliceAsync(rule.ForgeConnectionId)).Kind);
        var waiting = await RunAsync(fixture, requested.RunId);
        Assert.Equal((SourceSyncStatus.Active, category, 1), (waiting.Status, waiting.FailureCategory, waiting.NextPage));
        var limited = category == SourceErrorCategory.RateLimited;
        Assert.Equal(limited, waiting.WaitingUntil > DateTimeOffset.UtcNow);
        await using (var db = fixture.Identity.TenantDb())
        {
            Assert.Empty(await db.Repositories.ToArrayAsync(Ct));
            Assert.Equal(!limited, (await db.ForgeConnections.SingleAsync(Ct)).SyncNotBefore is not null);
            Assert.Equal(limited, (await db.DiscoveryRuns.SingleAsync(Ct)).NotBefore is not null);
        }
        Assert.Empty(await fixture.Jobs.OutstandingAsync(Corfedo.Features.Sources.Sync.ForgeSync.Definition, Ct));
        // While the connection waits a slice does nothing.
        var calls = fixture.ProviderCalls; fixture.ProviderStatus = 201;
        await fixture.RunSyncSliceAsync(rule.ForgeConnectionId);
        Assert.Equal(calls, fixture.ProviderCalls);
        await RequestAsync(fixture, rule);
        // The 429 of the App token request, without bucket headers, also blocked the scope; a manual request does not end that block.
        if (limited) await using (var system = fixture.Identity.SystemDb()) await system.ForgeThrottles.ExecuteDeleteAsync(Ct);
        await fixture.SynchronizeAsync(rule.ForgeConnectionId);
        var completed = await RunAsync(fixture, requested.RunId);
        Assert.Equal((SourceSyncStatus.Completed, (SourceErrorCategory?)null), (completed.Status, completed.FailureCategory));
    }

    // Each list entry keeps its own outcome: a moved repository links under its current name, an unreadable answer is recorded for its
    // entry alone while later entries continue, and an entry the run could not check is not counted as no longer matched.
    [Fact]
    public async Task List_entries_keep_their_own_outcomes_and_a_moved_repository_links_under_its_current_name()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var rule = await CreateListRuleAsync(fixture, ["org/first", "facebook/fresco", "org/broken", "org/last"]);
        fixture.BuildRepositories["42"] = ForgeTestFixture.Repository(42, "meta/fresco");
        var names = new Dictionary<string, Func<HttpContext, Task>>
        {
            ["org/first"] = Found(ForgeTestFixture.Repository(1, "org/first")), ["facebook/fresco"] = MovedTo(42), ["org/broken"] = Unreadable,
            ["org/last"] = Found(ForgeTestFixture.Repository(3, "org/last"))
        };
        ServeByName(fixture, names);
        var run = await fixture.DiscoverAsync(rule);
        Assert.Equal((SourceSyncStatus.Completed, (SourceErrorCategory?)null, 3, 3, 1),
            (run.Status, run.FailureCategory, run.RepositoriesSelected, run.RepositoriesAdded, run.RepositoriesUnavailable));
        var entries = await EntriesAsync(fixture, rule);
        Assert.Equal([("org/first", DiscoveryEntryOutcome.Added), ("facebook/fresco", DiscoveryEntryOutcome.Added), ("org/broken", DiscoveryEntryOutcome.InvalidResponse),
            ("org/last", DiscoveryEntryOutcome.Added)], entries.Select(x => (x.Repository, x.Outcome!.Value)));
        Assert.Equal([true, true, false, true], entries.Select(x => x.RepositoryId is not null));
        await using (var db = fixture.Identity.TenantDb())
            Assert.Equal(["1:org/first", "3:org/last", "42:meta/fresco"],
                (await db.Repositories.Select(x => x.ExternalRepositoryId + ":" + x.CurrentName).ToArrayAsync(Ct)).Order(StringComparer.Ordinal));
        // A linked repository whose answer cannot be read is not counted as no longer matched; a repository that is gone is.
        names["org/first"] = Unreadable; names["org/broken"] = Found(ForgeTestFixture.Repository(4, "org/broken")); names["org/last"] = Status(404);
        run = await fixture.DiscoverAsync(rule);
        Assert.Equal((SourceSyncStatus.Completed, 1, 1, 2), (run.Status, run.RepositoriesAdded, run.RepositoriesNoLongerMatched, run.RepositoriesUnavailable));
        Assert.Equal([DiscoveryEntryOutcome.InvalidResponse, DiscoveryEntryOutcome.AlreadyPresent, DiscoveryEntryOutcome.Added, DiscoveryEntryOutcome.NotFound],
            (await EntriesAsync(fixture, rule)).Select(x => x.Outcome!.Value));
        await using (var db = fixture.Identity.TenantDb()) Assert.Equal(4, await db.DiscoveryLinks.CountAsync(Ct));
    }

    // Failures of the credential, the limit or the transport are not about one entry: the page is not committed, a rejected credential
    // ends the run and the others keep it active while the run (rate limit) or the connection (unreachable forge) waits.
    [Theory]
    [InlineData(503, SourceErrorCategory.Unreachable)] [InlineData(429, SourceErrorCategory.RateLimited)] [InlineData(401, SourceErrorCategory.CredentialRejected)]
    public async Task Credential_limit_and_transport_failures_of_a_list_entry_fail_the_page(int status, SourceErrorCategory category)
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var rule = await CreateListRuleAsync(fixture, ["org/first", "org/failing"]);
        ServeByName(fixture, new() { ["org/first"] = Found(ForgeTestFixture.Repository(1, "org/first")), ["org/failing"] = Status(status) });
        var requested = await RequestAsync(fixture, rule);
        await fixture.RunSyncSliceAsync(rule.ForgeConnectionId);
        var run = await RunAsync(fixture, requested.RunId);
        Assert.Equal((category == SourceErrorCategory.CredentialRejected ? SourceSyncStatus.Cancelled : SourceSyncStatus.Active, category, 1),
            (run.Status, run.FailureCategory, run.NextPage));
        Assert.All(await EntriesAsync(fixture, rule), x => Assert.Null(x.Outcome));
        await using var db = fixture.Identity.TenantDb();
        Assert.Empty(await db.Repositories.ToArrayAsync(Ct));
        Assert.Equal(category == SourceErrorCategory.Unreachable, (await db.ForgeConnections.SingleAsync(Ct)).SyncNotBefore is not null);
        Assert.Equal(category == SourceErrorCategory.RateLimited, (await db.DiscoveryRuns.SingleAsync(Ct)).NotBefore is not null);
    }

    // A listing page that cannot be read ends the run with InvalidResponse and keeps the accepted page, without making the connection
    // wait: another rule and a change check of the connection still run, and the next request starts a fresh run.
    [Fact]
    public async Task An_unreadable_listing_page_ends_the_run_without_holding_the_connection()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var rule = await fixture.CreateRuleAsync();
        fixture.Pages[1] = new() { Repositories = [ForgeTestFixture.Repository(1)], HasMore = true };
        fixture.Pages[2] = new() { Repositories = [ForgeTestFixture.Repository(2)], HasMore = false };
        var unreadable = true;
        ServeByName(fixture, new() { ["org/other"] = Found(ForgeTestFixture.Repository(7, "org/other")) }, async context =>
        {
            if (!unreadable || context.Request.Query["page"] != "2") return false;
            await context.Response.WriteAsync("{}"); return true;
        });
        var other = await CreateListRuleAsync(fixture, ["org/other"], rule.ForgeConnectionId);
        var failing = await RequestAsync(fixture, rule); var listed = await RequestAsync(fixture, other);
        var check = (await fixture.Gateway(false).InvokeAsync(new RequestForgeSyncRequest { ForgeConnectionId = rule.ForgeConnectionId,
            Kind = SourceSyncKind.ChangeCheck }, fixture.Identity.Authority, Ct)).Run;
        await fixture.SynchronizeAsync(rule.ForgeConnectionId);
        var failed = await RunAsync(fixture, failing.RunId);
        Assert.Equal((SourceSyncStatus.Cancelled, SourceErrorCategory.InvalidResponse, 2, 1), (failed.Status, failed.FailureCategory, failed.NextPage, failed.RepositoriesAdded));
        Assert.Null(failed.WaitingUntil);
        Assert.Equal(SourceSyncStatus.Completed, (await RunAsync(fixture, listed.RunId)).Status);
        Assert.Equal(SourceSyncStatus.Completed, (await RunAsync(fixture, check.RunId)).Status);
        await using (var db = fixture.Identity.TenantDb())
        {
            Assert.Null((await db.ForgeConnections.SingleAsync(Ct)).SyncNotBefore);
            Assert.Equal(["1", "7"], (await db.Repositories.Select(x => x.ExternalRepositoryId).ToArrayAsync(Ct)).Order(StringComparer.Ordinal));
        }
        unreadable = false;
        var fresh = await RequestAsync(fixture, rule);
        Assert.NotEqual(failing.RunId, fresh.RunId);
        await fixture.SynchronizeAsync(rule.ForgeConnectionId);
        Assert.Equal((SourceSyncStatus.Completed, 1), ((await RunAsync(fixture, fresh.RunId)).Status, (await RunAsync(fixture, fresh.RunId)).RepositoriesAdded));
        Assert.Equal((SourceSyncStatus.Cancelled, SourceErrorCategory.InvalidResponse), ((await RunAsync(fixture, failing.RunId)).Status, (await RunAsync(fixture, failing.RunId)).FailureCategory));
    }

    private static async Task<DiscoveryRuleSnapshot> CreateListRuleAsync(ForgeTestFixture fixture, string[] repositories, Guid? connectionId = null)
    {
        var connection = connectionId ?? (await fixture.Gateway(false).InvokeAsync(fixture.Input(), fixture.Identity.Authority, Ct)).Connection.ForgeConnectionId;
        return (await fixture.Gateway(false).InvokeAsync(new SaveDiscoveryRuleRequest { ForgeConnectionId = connection, Name = "Listed",
            Repositories = repositories }, fixture.Identity.Authority, Ct)).Rule;
    }

    private static async Task<IReadOnlyList<DiscoveryRuleEntrySnapshot>> EntriesAsync(ForgeTestFixture fixture, DiscoveryRuleSnapshot rule) =>
        (await fixture.Gateway(false).InvokeAsync(new ListDiscoveryRuleEntriesRequest { RuleId = rule.RuleId }, fixture.Identity.Authority, Ct)).Entries;

    // Answers GitHub's repository-by-name route for the named repositories, then any other request the extra responder takes.
    private static void ServeByName(ForgeTestFixture fixture, Dictionary<string, Func<HttpContext, Task>> names, Func<HttpContext, Task<bool>>? other = null) =>
        fixture.RespondAsync = async context =>
        {
            const string prefix = "/api/v3/repos/";
            var path = context.Request.Path.Value!;
            if (path.StartsWith(prefix, StringComparison.Ordinal) && names.TryGetValue(path[prefix.Length..], out var respond)) { await respond(context); return true; }
            return other is not null && await other(context);
        };
    private static Func<HttpContext, Task> Found(GitHubRepository repository) => context => context.Response.WriteAsJsonAsync(new
    {
        id = repository.ExternalRepositoryId, node_id = repository.GlobalId, full_name = repository.FullName, clone_url = repository.CloneUrl, archived = repository.Archived,
        disabled = repository.Disabled, fork = repository.Fork, visibility = "private"
    });
    private static Func<HttpContext, Task> MovedTo(long id) => context =>
    {
        context.Response.StatusCode = 301;
        context.Response.Headers.Location = $"https://{context.Request.Host}/api/v3/repositories/{id}";
        return Task.CompletedTask;
    };
    private static Func<HttpContext, Task> Status(int status) => context => { context.Response.StatusCode = status; return Task.CompletedTask; };
    private static readonly Func<HttpContext, Task> Unreadable = context => context.Response.WriteAsync("{}");

    [Fact]
    public async Task Page_rollback_includes_generated_repository_configuration_links_progress_and_audit()
    {
        var fault = new RollbackAfterSave(async (db, ct) =>
        {
            Assert.Single(await db.Repositories.ToArrayAsync(ct)); Assert.Single(await db.DiscoveryLinks.ToArrayAsync(ct));
            Assert.Equal(2, (await db.DiscoveryRuns.SingleAsync(ct)).NextPage);
        }, db => db.ChangeTracker.Entries<DiscoveryRun>().Any(x => x.Entity.NextPage == 2));
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register, fault); var rule = await fixture.CreateRuleAsync();
        await RequestAsync(fixture, rule);
        await Assert.ThrowsAsync<InjectedCommitFailure>(() => fixture.RunSyncSliceAsync(rule.ForgeConnectionId));
        Assert.True(fault.Observed);
        await using var check = fixture.Identity.TenantDb();
        Assert.Empty(await check.Repositories.ToArrayAsync(Ct)); Assert.Empty(await check.RepositoryIndexConfigurations.ToArrayAsync(Ct));
        Assert.Empty(await check.DiscoveryLinks.ToArrayAsync(Ct)); Assert.Empty(await check.RepositoryConnections.ToArrayAsync(Ct));
        Assert.Equal(1, (await check.DiscoveryRuns.SingleAsync(Ct)).NextPage);
        Assert.False(await check.AuditEvents.AnyAsync(x => x.Action == "discovery.page.accepted", Ct));
    }

    [Fact]
    public async Task Requests_for_foreign_disabled_or_other_connections_rules_are_refused_without_provider_calls()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var gateway = fixture.Gateway(true);
        var rule = await fixture.CreateRuleAsync(); var other = await fixture.CreateRuleAsync(); var calls = fixture.ProviderCalls;
        var request = new RequestForgeSyncRequest { ForgeConnectionId = rule.ForgeConnectionId, Kind = SourceSyncKind.Discovery, RuleId = other.RuleId };
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(request, fixture.Identity.Authority, Ct))).Code);
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(request with { RuleId = Guid.NewGuid() },
            fixture.Identity.Authority, Ct))).Code);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(request with
            { ForgeConnectionId = Guid.NewGuid(), RuleId = null }, fixture.Identity.Authority, Ct))).Code);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(
            new GetSyncActivityRequest { RunId = Guid.NewGuid() }, fixture.Identity.Authority, Ct))).Code);
        var edit = new SaveDiscoveryRuleRequest { RuleId = rule.RuleId, ExpectedRevision = 1, ForgeConnectionId = rule.ForgeConnectionId, Name = "Off", Enabled = false };
        await gateway.InvokeAsync(edit, fixture.Identity.Authority, Ct);
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(request with { RuleId = rule.RuleId },
            fixture.Identity.Authority, Ct))).Code);
        await gateway.InvokeAsync(fixture.Input() with { ForgeConnectionId = rule.ForgeConnectionId, ExpectedRevision = 1, Credential = null, Enabled = false },
            fixture.Identity.Authority, Ct);
        Assert.Equal(FailureCode.Conflict, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(request with { Kind = SourceSyncKind.ChangeCheck,
            RuleId = null }, fixture.Identity.Authority, Ct))).Code);
        Assert.Equal(calls, fixture.ProviderCalls);
    }

    // Discovery stores archived, fork and visibility on create and refresh; Gateway scope filters read them from the authorized names.
    [Fact]
    public async Task Discovery_stores_repository_metadata_for_scope_filters()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var rule = await fixture.CreateRuleAsync(includeArchived: true);
        fixture.Pages[1] = new() { HasMore = false, Repositories = [ForgeTestFixture.Repository(42, archived: true, visibility: RepositoryVisibility.Public),
            ForgeTestFixture.Repository(43, fork: true), ForgeTestFixture.Repository(44)] };
        await fixture.DiscoverAsync(rule);
        Assert.Equal([(true, false, RepositoryVisibility.Public), (false, true, RepositoryVisibility.Private), (false, false, RepositoryVisibility.Private)], await StoredAsync());
        Assert.Equal(["42"], await SelectedAsync("archived:only"));
        Assert.Equal(["42", "44"], await SelectedAsync("fork:no"));
        Assert.Equal(["43", "44"], await SelectedAsync("visibility:private archived:no"));
        Assert.Equal(["43", "44"], await SelectedAsync("-archived:only"));

        fixture.Pages[1] = new() { HasMore = false, Repositories = [ForgeTestFixture.Repository(42),
            ForgeTestFixture.Repository(43, visibility: RepositoryVisibility.Public), ForgeTestFixture.Repository(44, archived: true, fork: true)] };
        await fixture.DiscoverAsync(rule);
        Assert.Equal([(false, false, RepositoryVisibility.Private), (false, false, RepositoryVisibility.Public), (true, true, RepositoryVisibility.Private)], await StoredAsync());
        Assert.Equal(["44"], await SelectedAsync("archived:only fork:only"));
        Assert.Equal(["43"], await SelectedAsync("visibility:public"));

        async Task<(bool, bool, RepositoryVisibility)[]> StoredAsync()
        {
            await using var db = fixture.Identity.TenantDb();
            return (await db.Repositories.OrderBy(x => x.ExternalRepositoryId).ToArrayAsync(Ct)).Select(x => (x.Archived, x.Fork, x.Visibility)).ToArray();
        }
        // External IDs of the repositories a query's scope filters select; negated filters move repositories to the excluded list.
        async Task<string[]> SelectedAsync(string query)
        {
            await fixture.WaitForReadStateAsync();
            var read = await fixture.GatewayReads.PrepareAsync(new() { Qualifiers = Corfedo.Features.Search.Query.CodeQueryParser.Parse(query).Scope });
            return [.. read.Selection!.View.Included.Select(x => x.Name["corfedo/repo".Length..]).Order()];
        }
    }

    [Fact]
    public async Task Final_bounded_page_reports_limit_reached_instead_of_claiming_complete_discovery()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var rule = await fixture.CreateRuleAsync(); var runId = Guid.NewGuid();
        await using (var db = fixture.Identity.TenantDb())
        {
            (await db.DiscoveryRules.SingleAsync(Ct)).RunGeneration = 1;
            db.DiscoveryRuns.Add(new() { RunId = runId, TenantId = fixture.Identity.Tenant, RuleId = rule.RuleId, RuleRevision = 1,
                ConnectionRevision = 1, Generation = 1, NextPage = 1000, ProviderCursor = "Installation:1000", StartedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        fixture.Pages[1000] = new() { Repositories = [ForgeTestFixture.Repository(42)], HasMore = true };
        await fixture.SynchronizeAsync(rule.ForgeConnectionId);
        var result = await RunAsync(fixture, runId);
        Assert.Equal((SourceSyncStatus.LimitReached, 1001), (result.Status, result.NextPage));
    }

    [Fact]
    public async Task Discovery_relationships_reject_cross_tenant_and_wrong_rule_references()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register); var rule = await fixture.CreateRuleAsync();
        var run = await fixture.DiscoverAsync(rule);
        await using var db = fixture.Identity.TenantDb(); var repository = await db.Repositories.SingleAsync(Ct);
        var otherRule = await fixture.CreateRuleAsync();
        db.DiscoveryLinks.Add(new() { TenantId = fixture.Identity.Tenant, RuleId = otherRule.RuleId, RepositoryId = repository.RepositoryId, LastSeenRunId = run.RunId });
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Ct));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
        await using var foreign = fixture.Identity.TenantDb(fixture.Identity.OtherTenant);
        foreign.DiscoveryRules.Add(new() { RuleId = Guid.NewGuid(), TenantId = fixture.Identity.OtherTenant, ForgeConnectionId = rule.ForgeConnectionId, Name = "Foreign" });
        var cross = await Assert.ThrowsAsync<DbUpdateException>(() => foreign.SaveChangesAsync(Ct));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(cross.InnerException).SqlState);
    }
}
