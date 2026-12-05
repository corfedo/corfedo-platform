using Corfedo.Runtime.Scheduling.Events;
using Microsoft.Extensions.DependencyInjection;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Sources;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Features.Sources;
using Corfedo.Features.Sources.Forge;
using Corfedo.Features.Sources.Sync;
using Corfedo.Work;
using Corfedo.Testing.Time;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Sources.Sync;

/// <summary>Change checks, first builds through automatic indexing, scheduling, rate-limit waits and the dispatcher.</summary>
[Trait("Category", "Integration")]
public sealed class ForgeSyncTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly string A = new('a', 40), B = new('b', 40);

    private static async Task<SyncActivitySnapshot> CheckAsync(ForgeTestFixture fixture, Guid connectionId)
    {
        var run = (await fixture.Gateway(false).InvokeAsync(new RequestForgeSyncRequest { ForgeConnectionId = connectionId, Kind = SourceSyncKind.ChangeCheck },
            fixture.Identity.Authority, Ct)).Run;
        await fixture.SynchronizeAsync(connectionId);
        return (await fixture.Gateway(false).InvokeAsync(new GetSyncActivityRequest { RunId = run.RunId }, fixture.Identity.Authority, Ct)).Run;
    }

    private static async Task<IndexBuild[]> BuildsAsync(ForgeTestFixture fixture)
    {
        await using var db = fixture.Identity.TenantDb();
        return await db.IndexBuilds.AsNoTracking().OrderBy(x => x.RepositoryId).ThenBy(x => x.Generation).ToArrayAsync(Ct);
    }

    private static async Task<DiscoveryRuleSnapshot> SaveAsync(ForgeTestFixture fixture, DiscoveryRuleSnapshot rule, bool automatic) =>
        (await fixture.Gateway(false).InvokeAsync(new SaveDiscoveryRuleRequest { RuleId = rule.RuleId, ExpectedRevision = rule.Revision,
            ForgeConnectionId = rule.ForgeConnectionId, Name = rule.Name, IndexAutomatically = automatic }, fixture.Identity.Authority, Ct)).Rule;

    // Only an enabled rule with automatic indexing that links a repository gives it a first build, applied to repositories it already
    // links when turned on; repositories with indexing disabled are never built. Turning it off stops first builds of new links.
    [Fact]
    public async Task First_builds_follow_automatic_indexing_and_skip_repositories_with_indexing_disabled()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        fixture.Pages[1] = new() { Repositories = [ForgeTestFixture.Repository(42), ForgeTestFixture.Repository(43)], HasMore = false };
        var rule = await fixture.CreateRuleAsync();
        await fixture.DiscoverAsync(rule);
        Assert.Empty(await BuildsAsync(fixture));
        await using (var db = fixture.Identity.TenantDb())
            await db.Repositories.Where(x => x.ExternalRepositoryId == "43").ExecuteUpdateAsync(x => x.SetProperty(r => r.IndexingEnabled, false), Ct);
        rule = Assert.Single((await fixture.Gateway(false).InvokeAsync(new ListDiscoveryRulesRequest(), fixture.Identity.Authority, Ct)).Rules);
        Assert.Equal(1, rule.NeverIndexedRepositories);
        // A second rule without automatic indexing linking the same repositories does not prevent it.
        await fixture.Gateway(false).InvokeAsync(new SaveDiscoveryRuleRequest { ForgeConnectionId = rule.ForgeConnectionId, Name = "Other" }, fixture.Identity.Authority, Ct);
        rule = await SaveAsync(fixture, rule, true);
        Assert.Equal(1, rule.NeverIndexedRepositories);
        await fixture.SynchronizeAsync(rule.ForgeConnectionId);
        var first = Assert.Single(await BuildsAsync(fixture));
        Assert.Equal((IndexBuildOrigin.AutomaticFirstBuild, rule.RuleId, (Guid?)null, (Guid?)null, A),
            (first.Origin, first.DiscoveryRuleId!.Value, first.RequestedBy, first.ForgeConnectionId, first.PinnedCommit));
        var check = Assert.Single((await fixture.Gateway(false).InvokeAsync(new ListSyncActivityRequest { Kind = SourceSyncKind.ChangeCheck },
            fixture.Identity.Authority, Ct)).Runs);
        Assert.Equal((SourceSyncTrigger.Manual, fixture.Identity.Actor, 1, 1, 1), (check.Trigger, check.RequestedBy!.Value, check.RepositoriesToCheck,
            check.RepositoriesChecked, check.BuildsRequested));
        // A repository a later run links gets its first build from the check that run requests.
        fixture.Pages[1] = new() { Repositories = [ForgeTestFixture.Repository(42), ForgeTestFixture.Repository(43), ForgeTestFixture.Repository(44)], HasMore = false };
        fixture.BuildRepositories["44"] = ForgeTestFixture.Repository(44);
        await fixture.DiscoverAsync(rule);
        Assert.Equal(2, (await BuildsAsync(fixture)).Length);
        rule = await SaveAsync(fixture, (await fixture.Gateway(false).InvokeAsync(new ListDiscoveryRulesRequest(), fixture.Identity.Authority, Ct)).Rules
            .Single(x => x.RuleId == rule.RuleId), false);
        fixture.Pages[1] = new() { Repositories = [ForgeTestFixture.Repository(45)], HasMore = false };
        await fixture.DiscoverAsync(rule);
        await CheckAsync(fixture, rule.ForgeConnectionId);
        Assert.Equal(2, (await BuildsAsync(fixture)).Length);
    }

    // The current desired build decides: covered inputs request nothing, a ref moved back to an earlier commit builds again, and a
    // failure at the latest commit waits for a new commit.
    [Fact]
    public async Task Change_checks_request_builds_for_new_inputs_only()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var request = await fixture.CreateBuildRequestAsync();
        await fixture.Gateway(false).InvokeAsync(request, fixture.Identity.Authority, Ct);
        var manual = Assert.Single(await BuildsAsync(fixture));
        Assert.Equal((IndexBuildOrigin.Manual, fixture.Identity.Actor), (manual.Origin, manual.RequestedBy!.Value));
        var connectionId = (await fixture.Gateway(false).InvokeAsync(new ListForgeConnectionsRequest(), fixture.Identity.Authority, Ct)).Connections.Single().ForgeConnectionId;
        var covered = await CheckAsync(fixture, connectionId);
        Assert.Equal((SourceSyncStatus.Completed, 1, 0, 0), (covered.Status, covered.RepositoriesChecked, covered.RepositoriesChanged, covered.BuildsRequested));
        fixture.Commit = B;
        Assert.Equal((1, 1), ((await CheckAsync(fixture, connectionId)).RepositoriesChanged, (await BuildsAsync(fixture)).Length - 1));
        fixture.Commit = A;
        await CheckAsync(fixture, connectionId);
        var builds = await BuildsAsync(fixture);
        Assert.Equal([(1L, A, IndexBuildState.Superseded), (2L, B, IndexBuildState.Superseded), (3L, A, IndexBuildState.Pending)],
            builds.Select(x => (x.Generation, x.PinnedCommit, x.State)));
        Assert.Equal((IndexBuildOrigin.ChangeCheck, connectionId), (builds[2].Origin, builds[2].ForgeConnectionId!.Value));
        await using (var db = fixture.Identity.TenantDb())
            await db.IndexBuilds.Where(x => x.Generation == 3).ExecuteUpdateAsync(x => x.SetProperty(b => b.State, IndexBuildState.Failed), Ct);
        Assert.Equal(0, (await CheckAsync(fixture, connectionId)).BuildsRequested);
        await fixture.WaitForReadStateAsync();
        var row = Assert.Single((await fixture.Gateway(false).InvokeAsync(new ListRepositoryDirectoryRequest { Source = connectionId }, fixture.Identity.Authority, Ct))
            .Repositories);
        Assert.Equal((A, true, (SourceErrorCategory?)null), (row.LastSeenCommit, row.FailedAtLatestCommit, row.LastCheckFailure));
        Assert.NotNull(row.LastCheckedAt);
        fixture.Commit = B;
        Assert.Equal(1, (await CheckAsync(fixture, connectionId)).BuildsRequested);
    }

    // Accepts the build of a generation and publishes it as the repository's serving build.
    private static async Task ServeAsync(ForgeTestFixture fixture, long generation)
    {
        await using var db = fixture.Identity.TenantDb();
        var build = await db.IndexBuilds.SingleAsync(x => x.Generation == generation, Ct);
        await db.IndexBuilds.Where(x => x.BuildId == build.BuildId).ExecuteUpdateAsync(x => x.SetProperty(b => b.State, IndexBuildState.Accepted)
            .SetProperty(b => b.AcceptedManifestHash, new byte[32]).SetProperty(b => b.CommittedAt, DateTimeOffset.UnixEpoch), Ct);
        db.RepositoryPublications.Add(new() { TenantId = build.TenantId, RepositoryId = build.RepositoryId, TargetBuildId = build.BuildId,
            ServingBuildId = build.BuildId, ServingCommittedAt = DateTimeOffset.UnixEpoch });
        await db.SaveChangesAsync(Ct);
    }

    // A ref that moves back to the serving commit leaves the newer build unneeded instead of building the serving commit again; the
    // repository reads as published. Inputs that change at the same commit are the rebuild reconciler's, so the check requests nothing.
    [Fact]
    public async Task Change_checks_drop_a_newer_build_when_the_ref_returns_to_the_serving_commit()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var request = await fixture.CreateBuildRequestAsync();
        await fixture.Gateway(false).InvokeAsync(request, fixture.Identity.Authority, Ct);
        await ServeAsync(fixture, 1);
        var connectionId = (await fixture.Gateway(false).InvokeAsync(new ListForgeConnectionsRequest(), fixture.Identity.Authority, Ct)).Connections.Single().ForgeConnectionId;
        fixture.Commit = B;
        Assert.Equal(1, (await CheckAsync(fixture, connectionId)).BuildsRequested);
        fixture.Commit = A;
        Assert.Equal(0, (await CheckAsync(fixture, connectionId)).BuildsRequested);
        Assert.Equal([(1L, A, IndexBuildState.Accepted), (2L, B, IndexBuildState.Unneeded)],
            (await BuildsAsync(fixture)).Select(x => (x.Generation, x.PinnedCommit, x.State)));
        Assert.Equal(0, (await CheckAsync(fixture, connectionId)).BuildsRequested);
        await fixture.WaitForReadStateAsync();
        var row = Assert.Single((await fixture.Gateway(false).InvokeAsync(new ListRepositoryDirectoryRequest { Source = connectionId }, fixture.Identity.Authority, Ct))
            .Repositories);
        Assert.Equal(RepositoryStatus.Searchable, row.Status);
        await using (var db = fixture.Identity.TenantDb())
        {
            db.TenantSettings.Add(new() { TenantId = fixture.Identity.Tenant, MaskCredentials = false });
            await db.SaveChangesAsync(Ct);
        }
        Assert.Equal(0, (await CheckAsync(fixture, connectionId)).BuildsRequested);
        Assert.Equal(2, (await BuildsAsync(fixture)).Length);
    }

    // A build pending at a newer output revision at the serving commit, requested by a newer release during a rolling update, covers a
    // change check at that commit: the check neither requests a build nor drops the pending one.
    [Fact]
    public async Task Change_checks_leave_a_build_at_a_newer_output_revision_alone()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var request = await fixture.CreateBuildRequestAsync();
        await fixture.Gateway(false).InvokeAsync(request, fixture.Identity.Authority, Ct);
        await ServeAsync(fixture, 1);
        await fixture.Gateway(false).InvokeAsync(request with { IdempotencyKey = Guid.NewGuid() }, fixture.Identity.Authority, Ct);
        await using (var db = fixture.Identity.TenantDb())
            await db.IndexBuilds.Where(x => x.Generation == 2)
                .ExecuteUpdateAsync(x => x.SetProperty(b => b.OutputRevision, Corfedo.Features.Engine.EngineCompatibility.OutputRevision + 1), Ct);
        var connectionId = (await fixture.Gateway(false).InvokeAsync(new ListForgeConnectionsRequest(), fixture.Identity.Authority, Ct)).Connections.Single().ForgeConnectionId;
        Assert.Equal(0, (await CheckAsync(fixture, connectionId)).BuildsRequested);
        Assert.Equal([(1L, A, IndexBuildState.Accepted), (2L, A, IndexBuildState.Pending)],
            (await BuildsAsync(fixture)).Select(x => (x.Generation, x.PinnedCommit, x.State)));
    }

    // A repository without commits is checked without a failure and without a build, a manual request says it has no commits, and
    // the first check after its first push gives it its first build.
    [Fact]
    public async Task Repositories_without_commits_are_checked_without_failure_and_build_after_their_first_push()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        fixture.EmptyRepository = true;
        var request = await fixture.CreateBuildRequestAsync();
        var manual = await Assert.ThrowsAsync<OperationFailure>(async () => await fixture.Gateway(false).InvokeAsync(request, fixture.Identity.Authority, Ct));
        Assert.Equal((FailureCode.Conflict, "The forge repository has no commits yet."), (manual.Code, manual.Message));
        var rule = await SaveAsync(fixture, Assert.Single((await fixture.Gateway(false).InvokeAsync(new ListDiscoveryRulesRequest(), fixture.Identity.Authority, Ct)).Rules),
            true);
        await fixture.SynchronizeAsync(rule.ForgeConnectionId);
        Assert.Empty(await BuildsAsync(fixture));
        var check = Assert.Single((await fixture.Gateway(false).InvokeAsync(new ListSyncActivityRequest { Kind = SourceSyncKind.ChangeCheck },
            fixture.Identity.Authority, Ct)).Runs);
        Assert.Equal((SourceSyncStatus.Completed, 1, 0, 0), (check.Status, check.RepositoriesChecked, check.RepositoriesFailed, check.BuildsRequested));
        await fixture.WaitForReadStateAsync();
        var row = Assert.Single((await fixture.Gateway(false).InvokeAsync(new ListRepositoryDirectoryRequest { Source = rule.ForgeConnectionId },
            fixture.Identity.Authority, Ct)).Repositories);
        Assert.Equal(((string?)null, (SourceErrorCategory?)null), (row.LastSeenCommit, row.LastCheckFailure));
        Assert.NotNull(row.LastCheckedAt);
        var connection = (await fixture.Gateway(false).InvokeAsync(new GetForgeConnectionRequest { ForgeConnectionId = rule.ForgeConnectionId },
            fixture.Identity.Authority, Ct)).Connection;
        Assert.Null(connection.LastErrorCategory);
        fixture.EmptyRepository = false;
        Assert.Equal(1, (await CheckAsync(fixture, rule.ForgeConnectionId)).BuildsRequested);
        var first = Assert.Single(await BuildsAsync(fixture));
        Assert.Equal((IndexBuildOrigin.AutomaticFirstBuild, A), (first.Origin, first.PinnedCommit));
    }

    // A lookup by forge ID that answers not found marks the connection's link missing, and with every eligible link missing the repository
    // is gone: it leaves name resolution and the default directory, stays readable by ID and is still checked. A check that finds it
    // again clears the mark, also when the forge reports it disabled.
    [Fact]
    public async Task A_repository_its_forge_no_longer_finds_is_gone_until_a_check_finds_it_again()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        await fixture.Gateway(false).InvokeAsync(await fixture.CreateBuildRequestAsync(), fixture.Identity.Authority, Ct);
        var connectionId = (await fixture.Gateway(false).InvokeAsync(new ListForgeConnectionsRequest(), fixture.Identity.Authority, Ct)).Connections.Single().ForgeConnectionId;
        fixture.Gone.Add(42);
        var missing = await CheckAsync(fixture, connectionId);
        Assert.Equal((1, 1), (missing.RepositoriesChecked, missing.RepositoriesFailed));
        long repositoryId;
        await using (var db = fixture.Identity.TenantDb())
        {
            var link = await db.RepositoryConnections.AsNoTracking().SingleAsync(Ct);
            var repository = await db.Repositories.AsNoTracking().SingleAsync(Ct);
            Assert.NotNull(link.MissingSince);
            Assert.Equal(link.MissingSince, repository.GoneSince);
            repositoryId = repository.RepositoryId;
        }
        await fixture.WaitForReadStateAsync();
        var gateway = fixture.Gateway(false);
        Assert.Empty((await gateway.InvokeAsync(new ListRepositoryDirectoryRequest(), fixture.Identity.Authority, Ct)).Repositories);
        var gone = Assert.Single((await gateway.InvokeAsync(new ListRepositoryDirectoryRequest { Gone = true }, fixture.Identity.Authority, Ct)).Repositories);
        Assert.Equal(repositoryId, gone.RepositoryId); Assert.NotNull(gone.GoneSince);
        var summary = await gateway.InvokeAsync(new SummarizeRepositoryDirectoryRequest(), fixture.Identity.Authority, Ct);
        Assert.Equal((0L, 1L), (summary.Total, summary.Gone));
        Assert.Equal(FailureCode.RepositoryNotFound, (await Assert.ThrowsAsync<OperationFailure>(async () =>
            await gateway.InvokeAsync(new FindRepositoryRequest { Name = "corfedo/repo42" }, fixture.Identity.Authority, Ct))).Code);
        Assert.NotNull((await gateway.InvokeAsync(new GetRepositoryRequest { RepositoryId = repositoryId }, fixture.Identity.Authority, Ct)).GoneSince);

        fixture.Gone.Clear();
        var found = await CheckAsync(fixture, connectionId);
        Assert.Equal((1, 0), (found.RepositoriesChecked, found.RepositoriesFailed));
        await using (var db = fixture.Identity.TenantDb())
            Assert.Null((await db.Repositories.AsNoTracking().SingleAsync(Ct)).GoneSince);
        await fixture.WaitForReadStateAsync();
        Assert.Equal(repositoryId, (await gateway.InvokeAsync(new FindRepositoryRequest { Name = "corfedo/repo42" }, fixture.Identity.Authority, Ct)).Repository!.RepositoryId);

        fixture.Gone.Add(42);
        await CheckAsync(fixture, connectionId);
        fixture.Gone.Clear(); fixture.BuildRepository = ForgeTestFixture.Repository(42, disabled: true);
        var disabled = await CheckAsync(fixture, connectionId);
        Assert.Equal((1, 1), (disabled.RepositoriesChecked, disabled.RepositoriesFailed));
        await using (var db = fixture.Identity.TenantDb())
            Assert.Equal(((DateTimeOffset?)null, (DateTimeOffset?)null),
                ((await db.RepositoryConnections.AsNoTracking().SingleAsync(Ct)).MissingSince, (await db.Repositories.AsNoTracking().SingleAsync(Ct)).GoneSince));
    }

    // A repository is gone only when every eligible connection link finds it missing, and the connection that checks and builds it is one
    // that still finds it. A listing that contains the repository clears its connection's mark, and deleting the connection that still
    // finds it leaves it gone.
    [Fact]
    public async Task Connections_that_still_find_a_repository_keep_it_and_check_it()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var rule = await fixture.CreateRuleAsync();
        await fixture.DiscoverAsync(rule);
        await using var db = fixture.Identity.TenantDb();
        // Presence changes are catalogue changes, published in the transaction of the context that writes them.
        var events = fixture.GatewayServices.GetRequiredService<PlatformEvents>();
        var first = await db.ForgeConnections.AsNoTracking().SingleAsync(Ct);
        var second = (await fixture.Gateway(false).InvokeAsync(fixture.Input() with { Name = "Second" }, fixture.Identity.Authority, Ct)).Connection;
        var link = await db.RepositoryConnections.SingleAsync(Ct);
        var other = new RepositoryConnection { TenantId = link.TenantId, RepositoryId = link.RepositoryId, ForgeConnectionId = second.ForgeConnectionId, Priority = 10 };
        db.RepositoryConnections.Add(other);
        RepositoryForgePresence.Observe(link, Missing(), DateTimeOffset.UtcNow);
        await SavePresenceAsync();
        Assert.Null(await GoneSinceAsync());
        await db.Repositories.ExecuteUpdateAsync(x => x.SetProperty(r => r.DesiredGeneration, 1), Ct);
        Assert.Empty(await SyncCandidates.Query(db, first.ForgeConnectionId).ToArrayAsync(Ct));
        Assert.Equal([link.RepositoryId], await SyncCandidates.Query(db, second.ForgeConnectionId).Select(x => x.RepositoryId).ToArrayAsync(Ct));
        var latest = DateTimeOffset.UtcNow.AddMinutes(1);
        RepositoryForgePresence.Observe(other, Missing(), latest);
        await SavePresenceAsync();
        Assert.Equal(latest, (await GoneSinceAsync())!.Value, TimeSpan.FromMilliseconds(1));
        // A link that is not eligible takes no part: the eligible one decides alone.
        RepositoryForgePresence.Listed(other); other.Eligible = false;
        await SavePresenceAsync();
        Assert.NotNull(await GoneSinceAsync());
        await fixture.DiscoverAsync(rule);
        Assert.Null(await db.RepositoryConnections.AsNoTracking().Where(x => x.ForgeConnectionId == first.ForgeConnectionId).Select(x => x.MissingSince).SingleAsync(Ct));
        Assert.Null(await GoneSinceAsync());

        db.ChangeTracker.Clear(); db.Attach(other);
        other.Eligible = true; RepositoryForgePresence.Observe(other, Missing(), latest);
        await SavePresenceAsync();
        Assert.Null(await GoneSinceAsync());
        var revision = await db.ForgeConnections.AsNoTracking().Where(x => x.ForgeConnectionId == first.ForgeConnectionId).Select(x => x.Revision).SingleAsync(Ct);
        await fixture.Gateway(false).InvokeAsync(new DeleteForgeConnectionRequest { ForgeConnectionId = first.ForgeConnectionId, ExpectedRevision = revision },
            fixture.Identity.Authority, Ct);
        Assert.Equal(latest, (await GoneSinceAsync())!.Value, TimeSpan.FromMilliseconds(1));

        ForgeRevisionResult Missing() => new() { Repository = new() { ExternalRepositoryId = "42", Name = "corfedo/repo42" }, Failure = ForgeErrorCategory.NotFound, Missing = true };
        async Task SavePresenceAsync()
        {
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            await db.SaveChangesAsync(Ct);
            await RepositoryForgePresence.UpdateAsync(db, events, link.TenantId, [link.RepositoryId], Ct);
            await transaction.CommitAsync(Ct);
        }
        Task<DateTimeOffset?> GoneSinceAsync() => db.Repositories.AsNoTracking().Select(x => x.GoneSince).SingleAsync(Ct);
    }

    // A check commits only what it was planned with: a repository whose indexing or configuration changed while its ref was resolved
    // is passed over, and a rejected credential ends the check.
    [Fact]
    public async Task Change_checks_revalidate_repositories_and_end_on_a_rejected_credential()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var request = await fixture.CreateBuildRequestAsync();
        await fixture.Gateway(false).InvokeAsync(request, fixture.Identity.Authority, Ct);
        var connectionId = (await fixture.Gateway(false).InvokeAsync(new ListForgeConnectionsRequest(), fixture.Identity.Authority, Ct)).Connections.Single().ForgeConnectionId;
        fixture.Commit = B;
        fixture.DuringRevisionCall = async () =>
        {
            fixture.DuringRevisionCall = null;
            await using var db = fixture.Identity.TenantDb();
            await db.Repositories.ExecuteUpdateAsync(x => x.SetProperty(r => r.IndexingEnabled, false));
        };
        var skipped = await CheckAsync(fixture, connectionId);
        Assert.Equal((SourceSyncStatus.Completed, 0, 0), (skipped.Status, skipped.RepositoriesChecked, skipped.BuildsRequested));
        Assert.Single(await BuildsAsync(fixture));
        await using (var db = fixture.Identity.TenantDb())
            await db.Repositories.ExecuteUpdateAsync(x => x.SetProperty(r => r.IndexingEnabled, true), Ct);
        fixture.ProviderStatus = 401;
        var rejected = await CheckAsync(fixture, connectionId);
        Assert.Equal((SourceSyncStatus.Cancelled, SourceErrorCategory.CredentialRejected, 0), (rejected.Status, rejected.FailureCategory, rejected.RepositoriesChecked));
        Assert.Single(await BuildsAsync(fixture));
    }

    // Scheduled work starts when due; a scheduled check that requested nothing is not kept, a manual request joins and keeps it.
    [Fact]
    public async Task Scheduled_runs_start_when_due_and_quiet_checks_are_kept_only_when_requested()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var rule = await fixture.CreateRuleAsync();
        await fixture.SynchronizeAsync(rule.ForgeConnectionId, scheduled: true);
        var runs = (await fixture.Gateway(false).InvokeAsync(new ListSyncActivityRequest(), fixture.Identity.Authority, Ct)).Runs;
        var discovery = Assert.Single(runs);
        Assert.Equal((SourceSyncKind.Discovery, SourceSyncTrigger.Scheduled, SourceSyncStatus.Completed, (Guid?)null),
            (discovery.Kind, discovery.Trigger, discovery.Status, discovery.RequestedBy));
        var connection = (await fixture.Gateway(false).InvokeAsync(new GetForgeConnectionRequest { ForgeConnectionId = rule.ForgeConnectionId }, fixture.Identity.Authority, Ct)).Connection;
        Assert.NotNull(connection.LastChangeCheckAt);
        Assert.Equal(connection.LastChangeCheckAt!.Value.AddMinutes(15), connection.NextChangeCheckAt!.Value, TimeSpan.FromSeconds(5));
        Assert.True(connection.NextDiscoveryAt > DateTimeOffset.UtcNow.AddHours(5));
        // Not due again: a slice starts nothing.
        await fixture.SynchronizeAsync(rule.ForgeConnectionId, scheduled: true);
        Assert.Single((await fixture.Gateway(false).InvokeAsync(new ListSyncActivityRequest(), fixture.Identity.Authority, Ct)).Runs);
        // A manual request turns a due scheduled check into a manual one, which is kept although it requested nothing.
        await using (var db = fixture.Identity.TenantDb())
            await db.ForgeConnections.ExecuteUpdateAsync(x => x.SetProperty(c => c.ScheduledCheckAt, DateTimeOffset.UtcNow.AddHours(-1)), Ct);
        await using (var db = fixture.Identity.TenantDb())
        {
            var tracked = await db.ForgeConnections.SingleAsync(Ct);
            db.ChangeCheckRuns.Add(new() { RunId = Guid.CreateVersion7(), TenantId = tracked.TenantId, ForgeConnectionId = tracked.ForgeConnectionId,
                ConnectionRevision = tracked.Revision, StartedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        var joined = await CheckAsync(fixture, rule.ForgeConnectionId);
        Assert.Equal((SourceSyncTrigger.Manual, SourceSyncStatus.Completed), (joined.Trigger, joined.Status));
        Assert.Single((await fixture.Gateway(false).InvokeAsync(new ListSyncActivityRequest { Kind = SourceSyncKind.ChangeCheck },
            fixture.Identity.Authority, Ct)).Runs);
    }

    // Past the slice deadline a check starts no further repository: the slice commits the repositories it resolved and the next one
    // continues after them. Repositories without a global ID are resolved one by one, so the deadline falls between them.
    [Fact]
    public async Task A_change_check_stops_starting_repositories_at_the_slice_deadline()
    {
        var time = new TestTimeProvider();
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register, time: time);
        fixture.Pages[1] = new() { Repositories = [ForgeTestFixture.Repository(42), ForgeTestFixture.Repository(43), ForgeTestFixture.Repository(44)], HasMore = false };
        fixture.BuildRepositories["43"] = ForgeTestFixture.Repository(43); fixture.BuildRepositories["44"] = ForgeTestFixture.Repository(44);
        var rule = await fixture.CreateRuleAsync();
        await fixture.DiscoverAsync(rule);
        await using (var db = fixture.Identity.TenantDb())
            await db.Repositories.ExecuteUpdateAsync(x => x.SetProperty(r => r.ExternalGlobalId, (string?)null), Ct);
        rule = await SaveAsync(fixture, rule, true);
        fixture.DuringRevisionCall = () => { time.Advance(TimeSpan.FromMinutes(3)); return Task.CompletedTask; };
        Assert.Equal(JobResultKind.Completed, (await fixture.RunSyncSliceAsync(rule.ForgeConnectionId)).Kind);
        var run = Assert.Single((await fixture.Gateway(false).InvokeAsync(new ListSyncActivityRequest { Kind = SourceSyncKind.ChangeCheck },
            fixture.Identity.Authority, Ct)).Runs);
        Assert.Equal((SourceSyncStatus.Active, 1, 1), (run.Status, run.RepositoriesChecked, run.BuildsRequested));
        fixture.DuringRevisionCall = null;
        await fixture.SynchronizeAsync(rule.ForgeConnectionId);
        run = (await fixture.Gateway(false).InvokeAsync(new GetSyncActivityRequest { RunId = run.RunId }, fixture.Identity.Authority, Ct)).Run;
        Assert.Equal((SourceSyncStatus.Completed, 3, 3), (run.Status, run.RepositoriesChecked, run.BuildsRequested));
    }

    // Below the reserve of an observed allowance, a slice's first request of that bucket is refused: the run waits until the reset
    // without health or a connection wait, and the job completes instead of retrying. The dispatcher enqueues one job per budget scope
    // and skips waiting runs, blocked scopes and busy scopes.
    [Fact]
    public async Task Rate_limits_make_sync_wait_and_the_dispatcher_runs_one_job_per_budget_scope()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var rule = await fixture.CreateRuleAsync();
        var connection = (await fixture.Gateway(false).InvokeAsync(new GetForgeConnectionRequest { ForgeConnectionId = rule.ForgeConnectionId }, fixture.Identity.Authority, Ct)).Connection;
        var reset = DateTimeOffset.UtcNow.AddMinutes(30);
        string scope;
        await using (var tenant = fixture.Identity.TenantDb()) scope = (await tenant.ForgeConnections.SingleAsync(Ct)).BudgetScope;
        await using (var db = fixture.Identity.SystemDb())
        {
            db.ForgeThrottles.Add(new() { BudgetScope = scope, Bucket = "core", Remaining = 10, Limit = 5000, ResetAt = reset, ObservedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }
        var requested = (await fixture.Gateway(false).InvokeAsync(new RequestForgeSyncRequest { ForgeConnectionId = rule.ForgeConnectionId, Kind = SourceSyncKind.Discovery },
            fixture.Identity.Authority, Ct)).Run;
        var calls = fixture.ProviderCalls;
        Assert.Equal(JobResultKind.Completed, (await fixture.RunSyncSliceAsync(rule.ForgeConnectionId)).Kind);
        // Only the App token request was sent, which spends no allowance; the listing was refused.
        Assert.Equal(calls + 1, fixture.ProviderCalls);
        var waiting = (await fixture.Gateway(false).InvokeAsync(new GetSyncActivityRequest { RunId = requested.RunId }, fixture.Identity.Authority, Ct)).Run;
        Assert.Equal((SourceSyncStatus.Active, (SourceErrorCategory?)null), (waiting.Status, waiting.FailureCategory));
        Assert.Equal(reset, waiting.WaitingUntil!.Value, TimeSpan.FromMilliseconds(1));
        await using (var db = fixture.Identity.TenantDb())
        {
            Assert.Equal(reset, (await db.DiscoveryRuns.SingleAsync(Ct)).NotBefore!.Value, TimeSpan.FromMilliseconds(1));
            var current = await db.ForgeConnections.SingleAsync(Ct);
            Assert.Equal(((DateTimeOffset?)null, (ForgeErrorCategory?)null), (current.SyncNotBefore, current.LastErrorCategory));
        }
        Assert.Empty(await fixture.DispatchAsync());
        // Once the allowance recovers, the dispatcher enqueues the scope's job; an outstanding job keeps the scope busy.
        await using (var system = fixture.Identity.SystemDb()) await system.ForgeThrottles.ExecuteUpdateAsync(x => x.SetProperty(t => t.Remaining, 4000), Ct);
        await using (var db = fixture.Identity.TenantDb())
            await db.DiscoveryRuns.ExecuteUpdateAsync(x => x.SetProperty(r => r.NotBefore, DateTimeOffset.UtcNow.AddSeconds(-1)), Ct);
        var scopeJob = Assert.Single(await fixture.DispatchAsync());
        Assert.Equal((ForgeSync.ScopeKey(scope), scopeJob.Id, false), (scopeJob.MergeKey!, Assert.Single(await fixture.DispatchAsync()).Id, scopeJob.FollowUp));
        await fixture.Jobs.ClearAsync(ForgeSync.Definition, Ct);
        await using (var db = fixture.Identity.SystemDb())
            await db.ForgeThrottles.ExecuteUpdateAsync(x => x.SetProperty(t => t.BlockedUntil, DateTimeOffset.UtcNow.AddMinutes(5)), Ct);
        Assert.Empty(await fixture.DispatchAsync());
        Assert.Equal(connection.Revision, (await fixture.Gateway(false).InvokeAsync(new GetForgeConnectionRequest { ForgeConnectionId = rule.ForgeConnectionId },
            fixture.Identity.Authority, Ct)).Connection.Revision);
    }

    // Every connection test refreshes the resolution path that change checks use: the save records GraphQL, a test against a forge
    // whose GraphQL endpoint answers 404 records REST and the next check resolves without GraphQL, and a test after the endpoint is
    // back records GraphQL again.
    [Fact]
    public async Task Each_connection_test_refreshes_the_resolution_path_that_change_checks_use()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        fixture.Pages[1] = new() { Repositories = [ForgeTestFixture.Repository(42), ForgeTestFixture.Repository(43)], HasMore = false };
        fixture.BuildRepositories["43"] = ForgeTestFixture.Repository(43);
        var rule = await fixture.CreateRuleAsync();
        await fixture.DiscoverAsync(rule);
        await SaveAsync(fixture, rule, true);
        await fixture.SynchronizeAsync(rule.ForgeConnectionId);
        async Task<RevisionResolution?> ResolutionAsync()
        {
            await using var db = fixture.Identity.TenantDb();
            return (await db.ForgeConnections.SingleAsync(Ct)).RevisionResolution;
        }
        async Task TestAsync() => Assert.True((await fixture.Gateway(false).InvokeAsync(new TestForgeConnectionRequest { ForgeConnectionId = rule.ForgeConnectionId },
            fixture.Identity.Authority, Ct)).Succeeded);
        Assert.Equal(RevisionResolution.GraphQL, await ResolutionAsync());
        var gone = true; var queries = 0;
        fixture.RespondAsync = async context =>
        {
            if (!context.Request.Path.Value!.EndsWith("/graphql", StringComparison.Ordinal)) return false;
            Interlocked.Increment(ref queries);
            if (!gone) return false;
            context.Response.StatusCode = 404; await context.Response.WriteAsync("""{"message":"Not Found"}""", Ct);
            return true;
        };
        await TestAsync();
        Assert.Equal((RevisionResolution.Rest, 1), (await ResolutionAsync(), queries));
        fixture.Commit = B;
        var check = await CheckAsync(fixture, rule.ForgeConnectionId);
        Assert.Equal((SourceSyncStatus.Completed, 2, 2, 1), (check.Status, check.RepositoriesChecked, check.BuildsRequested, queries));
        gone = false;
        await TestAsync();
        Assert.Equal(RevisionResolution.GraphQL, await ResolutionAsync());
    }

    // Two repositories with automatic indexing, checked once so both have builds and are change-check candidates, with a core row
    // below the sync reserve recorded afterwards; returns the connection and the reset.
    private static async Task<(Guid ConnectionId, DateTimeOffset Reset)> LowCoreAsync(ForgeTestFixture fixture)
    {
        fixture.Pages[1] = new() { Repositories = [ForgeTestFixture.Repository(42), ForgeTestFixture.Repository(43)], HasMore = false };
        fixture.BuildRepositories["43"] = ForgeTestFixture.Repository(43);
        var rule = await fixture.CreateRuleAsync();
        await fixture.DiscoverAsync(rule);
        await SaveAsync(fixture, rule, true);
        await fixture.SynchronizeAsync(rule.ForgeConnectionId);
        Assert.Equal(2, (await BuildsAsync(fixture)).Length);
        var reset = DateTimeOffset.UtcNow.AddMinutes(30);
        await using var db = fixture.Identity.TenantDb();
        var scope = (await db.ForgeConnections.SingleAsync(Ct)).BudgetScope;
        await using var system = fixture.Identity.SystemDb();
        system.ForgeThrottles.Add(new() { BudgetScope = scope, Bucket = "core", Remaining = 10, Limit = 5000, ResetAt = reset, ObservedAt = DateTimeOffset.UtcNow });
        await system.SaveChangesAsync(Ct);
        return (rule.ForgeConnectionId, reset);
    }

    // A GitHub App check resolves the repository with a global ID through GraphQL; the next one needs REST, which a core bucket below
    // the reserve refuses. The leading result is committed, the run waits until the reset, and no health failure is recorded.
    [Fact]
    public async Task A_refusal_commits_the_leading_results_and_the_run_waits_without_health()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var (connectionId, reset) = await LowCoreAsync(fixture);
        await using (var db = fixture.Identity.TenantDb())
            await db.Repositories.Where(x => x.ExternalRepositoryId == "43").ExecuteUpdateAsync(x => x.SetProperty(r => r.ExternalGlobalId, (string?)null), Ct);
        fixture.Commit = B;
        var run = await CheckAsync(fixture, connectionId);
        Assert.Equal((SourceSyncStatus.Active, 1, 1, (SourceErrorCategory?)null), (run.Status, run.RepositoriesChecked, run.BuildsRequested, run.FailureCategory));
        Assert.Equal(reset, run.WaitingUntil!.Value, TimeSpan.FromMilliseconds(1));
        await using (var db = fixture.Identity.TenantDb())
        {
            Assert.Equal(reset, (await db.ChangeCheckRuns.SingleAsync(x => x.State == ChangeCheckState.Active, Ct)).NotBefore!.Value, TimeSpan.FromMilliseconds(1));
            var connection = await db.ForgeConnections.SingleAsync(Ct);
            Assert.Equal(((DateTimeOffset?)null, (ForgeErrorCategory?)null), (connection.SyncNotBefore, connection.LastErrorCategory));
            var first = await db.Repositories.Where(x => x.ExternalRepositoryId == "42").Select(x => x.RepositoryId).SingleAsync(Ct);
            Assert.Equal([first], (await BuildsAsync(fixture)).Where(x => x.PinnedCommit == B).Select(x => x.RepositoryId));
        }
    }

    // A core bucket below the reserve refuses the connection's discovery, which lists through REST, but not its change check, which
    // resolves through GraphQL: the discovery run waits while the check runs to completion.
    [Fact]
    public async Task A_low_core_bucket_pauses_neither_graphql_change_checks_nor_the_connections_other_run()
    {
        await using var fixture = await ForgeTestFixture.CreateAsync(TestOperations.Register);
        var (connectionId, reset) = await LowCoreAsync(fixture);
        var gateway = fixture.Gateway(false);
        var discovery = (await gateway.InvokeAsync(new RequestForgeSyncRequest { ForgeConnectionId = connectionId, Kind = SourceSyncKind.Discovery },
            fixture.Identity.Authority, Ct)).Run;
        fixture.Commit = B;
        var check = await CheckAsync(fixture, connectionId);
        Assert.Equal((SourceSyncStatus.Completed, 2, 2), (check.Status, check.RepositoriesChecked, check.BuildsRequested));
        var waiting = (await gateway.InvokeAsync(new GetSyncActivityRequest { RunId = discovery.RunId }, fixture.Identity.Authority, Ct)).Run;
        Assert.Equal(SourceSyncStatus.Active, waiting.Status);
        Assert.Equal(reset, waiting.WaitingUntil!.Value, TimeSpan.FromMilliseconds(1));
    }
}
