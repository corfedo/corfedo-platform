using System.Security.Cryptography;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Sources;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Catalog;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Tests.Repositories.Directory;

[Trait("Category", "Integration")]
public sealed class RepositoryDirectoryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static string Commit(string label) => Convert.ToHexStringLower(SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(label)));
    // Committer date of an accepted build's commit: a day later per generation, an hour earlier per repository in fixture order.
    private static readonly string[] Names = ["searchable", "failed", "indexing", "running", "updating", "superseded", "disabled", "never", "deleted", "broken", "unavailable"];
    private static DateTimeOffset Committed(string repository, long generation) =>
        new DateTimeOffset(2026, 10, 20, 12, 32, 5, TimeSpan.Zero).AddDays(generation).AddHours(-Array.IndexOf(Names, repository));

    // Rows carry statuses, current builds with running phases and published builds from build, attempt, publication and reconciliation
    // records; status, build state and source filters page by name or by last publication with cursors bound to every filter and the order; a member sees only repositories it can
    // identify, and a deleted repository is not listed.
    [Fact]
    public async Task Directory_lists_statuses_and_published_builds_with_filters_and_bound_cursors()
    {
        await using var identity = await AccessTestData.AdministratorAsync();
        Guid source;
        Dictionary<string, Guid> builds = [];
        await using (var tenant = identity.TenantDb())
        {
            using var encryption = new SecretEncryption("directory-test", new Dictionary<string, byte[]> { ["directory-test"] = RandomNumberGenerator.GetBytes(32) });
            var secret = new SecretStorage(tenant, encryption).AddTenant(identity.Tenant, "forge-token", "test-token"u8);
            var connection = new ForgeConnection { ForgeConnectionId = Guid.NewGuid(), TenantId = identity.Tenant, ForgeOrigin = "https://github.com",
                Name = "github", CredentialRef = secret, BudgetScope = "test" };
            source = connection.ForgeConnectionId;
            var repositories = Names.Select(x => CatalogTestData.NewRepository(identity.Tenant, x)).ToArray();
            tenant.Add(connection); tenant.AddRange(repositories);
            await tenant.SaveChangesAsync(Ct);
            var byName = repositories.ToDictionary(x => x.CurrentName["corfedo/".Length..]);
            IndexBuild Build(string repository, long generation, IndexBuildState state)
            {
                var build = new IndexBuild { TenantId = identity.Tenant, RepositoryId = byName[repository].RepositoryId, BuildId = Guid.NewGuid(),
                    Generation = generation, ConfigurationRevision = 1, SettingsHash = new byte[32], WorkspaceInputsHash = new byte[32], PolicyHash = new byte[32], PolicyRevision = 1, ArtifactFormat = 1, PinnedCommit = Commit($"{repository}-{generation}"),
                    RequestIdempotencyKey = Guid.NewGuid(), RequestedBy = identity.Actor,
                    RequestedAt = DateTimeOffset.UtcNow, RefSelector = "refs/heads/main", State = state, AcceptedManifestHash = state == IndexBuildState.Accepted ? new byte[32] : null,
                    CommittedAt = state == IndexBuildState.Accepted ? Committed(repository, generation) : null };
                builds[$"{repository}-{generation}"] = build.BuildId;
                byName[repository].DesiredGeneration = Math.Max(byName[repository].DesiredGeneration, generation);
                tenant.Add(build);
                return build;
            }
            // Each publication is a minute later than the previous one.
            var published = DateTimeOffset.UtcNow.AddHours(-1);
            void Publish(IndexBuild target, IndexBuild? serving) => tenant.Add(new RepositoryPublication { TenantId = identity.Tenant,
                RepositoryId = target.RepositoryId, TargetBuildId = target.BuildId, ServingBuildId = serving?.BuildId, ServingCommittedAt = serving?.CommittedAt,
                PublishedAt = serving is null ? null : published = published.AddMinutes(1),
                PublishedPolicyRevision = serving is null ? null : 1, PublishedReplicaCount = serving is null ? null : 1, PublishedRetentionSeconds = serving is null ? null : 60 });
            var searchable = Build("searchable", 1, IndexBuildState.Accepted); Publish(searchable, searchable);
            var failedServing = Build("failed", 1, IndexBuildState.Accepted); Build("failed", 2, IndexBuildState.Failed); Publish(failedServing, failedServing);
            Build("indexing", 1, IndexBuildState.Pending);
            var running = Build("running", 1, IndexBuildState.Running); running.CurrentAttemptNumber = 1;
            var replaced = Build("superseded", 1, IndexBuildState.Accepted); Build("superseded", 2, IndexBuildState.Superseded); Publish(replaced, replaced);
            var older = Build("updating", 1, IndexBuildState.Accepted); Publish(Build("updating", 2, IndexBuildState.Accepted), older);
            Build("broken", 1, IndexBuildState.Failed);
            var unserved = Build("unavailable", 1, IndexBuildState.Accepted); Publish(unserved, unserved);
            tenant.Add(new RepositoryReconciliation { TenantId = identity.Tenant, RepositoryId = unserved.RepositoryId,
                Outcome = ReconciliationOutcome.Unavailable });
            (byName["disabled"].IndexingEnabled, byName["superseded"].IndexingEnabled) = (false, false);
            byName["superseded"].Archived = true;
            (byName["running"].Fork, byName["searchable"].Fork) = (true, true);
            byName["searchable"].Visibility = RepositoryVisibility.Public;
            var checkedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
            (byName["failed"].LastCheckedAt, byName["failed"].LastSeenCommit) = (checkedAt, Commit("failed-2"));
            (byName["failed"].LastCheckFailure, byName["failed"].LastCheckFailedAt) = (ForgeErrorCategory.RateLimited, checkedAt);
            byName["deleted"].Lifecycle = RepositoryLifecycle.Deleting;
            await tenant.SaveChangesAsync(Ct);
            var now = DateTimeOffset.UtcNow;
            await using (var system = identity.SystemDb())
            {
                var node = new EngineNode { NodeId = "indexer-directory", Role = EngineNodeRole.Indexer, Incarnation = Guid.NewGuid(), ProtocolVersion = 1,
                    ArtifactFormat = 1, MaximumBuildMemoryBytes = 1, Slots = 1, StorageBackends = ["shared"], RegisteredAt = now, LastHeartbeatAt = now };
                system.Add(node);
                await system.SaveChangesAsync(Ct);
                system.Add(new EngineIncarnation { NodeId = node.NodeId, Incarnation = node.Incarnation, RegistrationHash = new byte[32], RegisteredAt = now });
                await system.SaveChangesAsync(Ct);
                tenant.Add(new IndexBuildAttempt { TenantId = identity.Tenant, RepositoryId = running.RepositoryId, BuildId = running.BuildId, AttemptNumber = 1,
                    WorkerId = node.NodeId, WorkerIncarnation = node.Incarnation, CreatedAt = now, AssignedAt = now,
                    State = IndexAttemptState.Running, Phase = (int)BuildPhase.Extracting,
                    CompletionCapacityHeld = true, MaximumOutputBytes = 1024, StorageChargeBytes = 1024 });
            }
            tenant.AddRange(new[] { "searchable", "failed", "indexing" }.Select(x =>
                new RepositoryConnection { TenantId = identity.Tenant, RepositoryId = byName[x].RepositoryId, ForgeConnectionId = source }));
            tenant.Add(new RepositoryActorGrant { TenantId = identity.Tenant, ActorId = identity.OtherActor, RepositoryId = byName["failed"].RepositoryId,
                Role = RepositoryRole.SecurityReader });
            (await tenant.TenantAccessStates.SingleAsync(Ct)).Revision++;
            await tenant.SaveAuthorityAsync();
        }
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register);
        var gateway = transport.LocalCatalog;
        var member = identity.Authority with { ActorId = identity.OtherActor, ContinuityId = Guid.NewGuid() };
        async Task<RepositoryDirectoryEntry[]> All(InvocationAuthority caller, ListRepositoryDirectoryRequest request)
        {
            var entries = new List<RepositoryDirectoryEntry>();
            var totals = new List<long>();
            request = request with { Limit = 2 };
            while (true)
            {
                var page = await gateway.InvokeAsync(request, caller, Ct);
                Assert.True(page.Repositories.Count <= 2);
                entries.AddRange(page.Repositories);
                totals.Add(page.Total);
                // Every page counts all matches of the filters, not the rows after its cursor.
                if (page.NextCursor is null) { Assert.All(totals, total => Assert.Equal(entries.Count, total)); return [.. entries]; }
                request = request with { Cursor = page.NextCursor };
            }
        }

        var all = (await All(identity.Authority, new())).ToDictionary(x => x.Name["github.com/corfedo/".Length..]);
        Assert.Equal(["broken", "disabled", "failed", "indexing", "never", "running", "searchable", "superseded", "unavailable", "updating"], all.Keys);
        RepositoryBuild InProgress(RepositoryIndexingPhase phase) => new() { State = RepositoryBuildState.InProgress, Phase = phase };
        var failedBuild = new RepositoryBuild { State = RepositoryBuildState.Failed };
        Assert.Equal((RepositoryStatus.Searchable, (RepositoryBuild?)null, builds["searchable-1"], Commit("searchable-1"), (DateTimeOffset?)Committed("searchable", 1)),
            (all["searchable"].Status, all["searchable"].Build, all["searchable"].PublishedBuildId, all["searchable"].PublishedCommit,
                all["searchable"].PublishedCommitDate));
        // A failed update leaves the published build searchable; a failed first build leaves nothing to search.
        Assert.Equal((RepositoryStatus.Searchable, failedBuild, builds["failed-1"], Commit("failed-1")),
            (all["failed"].Status, all["failed"].Build, all["failed"].PublishedBuildId, all["failed"].PublishedCommit));
        Assert.Equal((RepositoryStatus.Failed, failedBuild, (Guid?)null), (all["broken"].Status, all["broken"].Build, all["broken"].PublishedBuildId));
        Assert.Equal((RepositoryStatus.Indexing, InProgress(RepositoryIndexingPhase.Queued), (Guid?)null),
            (all["indexing"].Status, all["indexing"].Build, all["indexing"].PublishedBuildId));
        Assert.Equal((RepositoryStatus.Searchable, InProgress(RepositoryIndexingPhase.Publishing), builds["updating-1"]),
            (all["updating"].Status, all["updating"].Build, all["updating"].PublishedBuildId));
        Assert.Equal((RepositoryStatus.Indexing, InProgress(RepositoryIndexingPhase.Extracting)), (all["running"].Status, all["running"].Build));
        Assert.Equal((RepositoryStatus.Searchable, (RepositoryBuild?)null, builds["superseded-1"]),
            (all["superseded"].Status, all["superseded"].Build, all["superseded"].PublishedBuildId));
        // A published build that no search node serves leaves the repository unavailable.
        Assert.Equal((RepositoryStatus.Unavailable, (RepositoryBuild?)null, builds["unavailable-1"]),
            (all["unavailable"].Status, all["unavailable"].Build, all["unavailable"].PublishedBuildId));
        // Status says whether search serves the repository, whether indexing is on or off: turned off, a published build stays searchable and
        // a repository without one is not indexed.
        Assert.Equal((RepositoryStatus.NotIndexed, (RepositoryBuild?)null, false), (all["disabled"].Status, all["disabled"].Build, all["disabled"].IndexingEnabled));
        Assert.Equal((RepositoryStatus.Searchable, false), (all["superseded"].Status, all["superseded"].IndexingEnabled));
        Assert.Equal(["disabled", "superseded"], all.Where(x => !x.Value.IndexingEnabled).Select(x => x.Key));
        Assert.Equal(["github.com/corfedo/disabled", "github.com/corfedo/superseded"],
            (await All(identity.Authority, new() { IndexingEnabled = false })).Select(x => x.Name));
        Assert.Equal(8, (await All(identity.Authority, new() { IndexingEnabled = true })).Length);
        Assert.Equal((RepositoryStatus.NotIndexed, (RepositoryBuild?)null, (DateTimeOffset?)null, (DateTimeOffset?)null),
            (all["never"].Status, all["never"].Build, all["never"].PublishedAt, all["never"].PublishedCommitDate));
        Assert.NotNull(all["searchable"].PublishedAt);
        Assert.All(all.Values, x => Assert.Equal(("GitHub", "github.com", true), (x.Provider, x.ForgeHost, x.CodeReadable)));

        Assert.Equal(["github.com/corfedo/broken"], (await All(identity.Authority, new() { Status = RepositoryStatus.Failed })).Select(x => x.Name));
        // The forge's flags are listed and filter in both directions; filters combine.
        Assert.Equal([("running", false, true, false), ("searchable", false, true, true), ("superseded", true, false, false)],
            all.Where(x => x.Value.Archived || x.Value.Fork || x.Value.Public).Select(x => (x.Key, x.Value.Archived, x.Value.Fork, x.Value.Public)));
        Assert.Equal(["github.com/corfedo/superseded"], (await All(identity.Authority, new() { Archived = true })).Select(x => x.Name));
        Assert.Equal(9, (await All(identity.Authority, new() { Archived = false })).Length);
        Assert.Equal(["github.com/corfedo/running", "github.com/corfedo/searchable"], (await All(identity.Authority, new() { Fork = true })).Select(x => x.Name));
        Assert.Equal(["github.com/corfedo/searchable"], (await All(identity.Authority, new() { Public = true })).Select(x => x.Name));
        Assert.Equal(["github.com/corfedo/running"], (await All(identity.Authority, new() { Fork = true, Public = false })).Select(x => x.Name));
        Assert.Equal(["github.com/corfedo/unavailable"], (await All(identity.Authority, new() { Status = RepositoryStatus.Unavailable })).Select(x => x.Name));
        Assert.Equal(["github.com/corfedo/broken", "github.com/corfedo/failed"],
            (await All(identity.Authority, new() { Build = RepositoryBuildState.Failed })).Select(x => x.Name));
        Assert.Equal(["github.com/corfedo/updating"],
            (await All(identity.Authority, new() { Status = RepositoryStatus.Searchable, Build = RepositoryBuildState.InProgress })).Select(x => x.Name));
        Assert.Equal(["github.com/corfedo/failed", "github.com/corfedo/indexing", "github.com/corfedo/searchable"],
            (await All(identity.Authority, new() { Source = source })).Select(x => x.Name));
        Assert.Equal(["github.com/corfedo/indexing"], (await All(identity.Authority, new() { Source = source, Query = "IND" })).Select(x => x.Name));
        Assert.Equal(["github.com/corfedo/indexing"], (await All(identity.Authority, new() { Query = "GitHub.com/corfedo/ind" })).Select(x => x.Name));
        Assert.Empty(await All(identity.Authority, new() { Query = "corfedo_" }));
        // Last published first, in publication order (searchable, failed, superseded, updating, unavailable); then the rest by descending ID.
        var unpublished = new[] { "indexing", "running", "disabled", "never", "broken" }.OrderByDescending(x => all[x].RepositoryId);
        Assert.Equal(["unavailable", "updating", "superseded", "failed", "searchable", .. unpublished],
            (await All(identity.Authority, new() { Sort = RepositoryDirectorySort.LastPublished })).Select(x => x.Name["github.com/corfedo/".Length..]));
        Assert.Equal(["github.com/corfedo/failed", "github.com/corfedo/searchable"],
            (await All(identity.Authority, new() { Sort = RepositoryDirectorySort.LastPublished, Source = source, Query = "a" })).Select(x => x.Name));
        // Newest commit date of the published build first (searchable, failed, updating, superseded, unavailable); then the rest by descending ID.
        Assert.Equal(["searchable", "failed", "updating", "superseded", "unavailable", .. unpublished],
            (await All(identity.Authority, new() { Sort = RepositoryDirectorySort.LastCommit })).Select(x => x.Name["github.com/corfedo/".Length..]));
        Assert.Empty(await All(identity.Authority, new() { Source = source, IndexingEnabled = false }));
        Assert.Empty(await All(identity.Authority, new() { Source = Guid.NewGuid() }));
        Assert.Equal([("github.com/corfedo/failed", false)], (await All(member, new())).Select(x => (x.Name, x.CodeReadable)));
        // The latest change check is listed only where the caller has the repository's IndexingRead.
        Assert.Equal((Commit("failed-2"), (SourceErrorCategory?)SourceErrorCategory.RateLimited, true),
            (all["failed"].LastSeenCommit, all["failed"].LastCheckFailure, all["failed"].FailedAtLatestCommit));
        Assert.NotNull(all["failed"].LastCheckedAt);
        var listed = Assert.Single(await All(member, new()));
        Assert.Equal(((DateTimeOffset?)null, (string?)null, (SourceErrorCategory?)null, (DateTimeOffset?)null, false),
            (listed.LastCheckedAt, listed.LastSeenCommit, listed.LastCheckFailure, listed.LastCheckFailedAt, listed.FailedAtLatestCommit));

        // The summary counts the same repositories per status and per build state, each caller only those it can identify.
        var summary = await gateway.InvokeAsync(new SummarizeRepositoryDirectoryRequest(), identity.Authority, Ct);
        Assert.Equal(10, summary.Total);
        Assert.Equal([(RepositoryStatus.Searchable, 4L), (RepositoryStatus.Unavailable, 1L), (RepositoryStatus.Indexing, 2L), (RepositoryStatus.Failed, 1L),
            (RepositoryStatus.NotIndexed, 2L)], summary.Statuses.Select(x => (x.Status, x.Repositories)));
        Assert.Equal(2, summary.IndexingOff);
        Assert.Equal([(RepositoryBuildState.InProgress, 3L), (RepositoryBuildState.Failed, 2L)], summary.Builds.Select(x => (x.State, x.Repositories)));
        var memberSummary = await gateway.InvokeAsync(new SummarizeRepositoryDirectoryRequest(), member, Ct);
        Assert.Equal((1L, RepositoryStatus.Searchable, RepositoryBuildState.Failed),
            (memberSummary.Total, Assert.Single(memberSummary.Statuses).Status, Assert.Single(memberSummary.Builds).State));

        // The repository read carries the same status and published build, with the published build's ref and the forge page.
        var updating = await gateway.InvokeAsync(new GetRepositoryRequest { RepositoryId = all["updating"].RepositoryId }, identity.Authority, Ct);
        // The commit date is the published build's, not that of the accepted build waiting to serve.
        Assert.Equal((RepositoryStatus.Searchable, InProgress(RepositoryIndexingPhase.Publishing), builds["updating-1"], Commit("updating-1"),
                (DateTimeOffset?)Committed("updating", 1), all["updating"].PublishedAt),
            (updating.Status, updating.Build, updating.PublishedBuildId, updating.PublishedCommit, updating.PublishedCommitDate, updating.PublishedAt));
        Assert.Equal(("refs/heads/main", "https://github.com/corfedo/updating"), (updating.PublishedRef, updating.WebUrl));
        var never = await gateway.InvokeAsync(new GetRepositoryRequest { RepositoryId = all["never"].RepositoryId }, identity.Authority, Ct);
        Assert.Equal((RepositoryStatus.NotIndexed, (string?)null, (string?)null), (never.Status, never.PublishedCommit, never.PublishedRef));

        // The latest change check is part of the read for callers with the repository's IndexingRead only.
        var failed = await gateway.InvokeAsync(new GetRepositoryRequest { RepositoryId = all["failed"].RepositoryId }, identity.Authority, Ct);
        Assert.Equal((all["failed"].LastCheckedAt, Commit("failed-2"), (SourceErrorCategory?)SourceErrorCategory.RateLimited, all["failed"].LastCheckFailedAt, true),
            (failed.LastCheckedAt, failed.LastSeenCommit, failed.LastCheckFailure, failed.LastCheckFailedAt, failed.FailedAtLatestCommit));
        Assert.NotNull(failed.LastCheckedAt);
        var withoutIndexing = await gateway.InvokeAsync(new GetRepositoryRequest { RepositoryId = all["failed"].RepositoryId }, member, Ct);
        Assert.False(withoutIndexing.Permissions.HasFlag(RepositoryPermissions.IndexingRead));
        Assert.Equal(((DateTimeOffset?)null, (string?)null, (SourceErrorCategory?)null, (DateTimeOffset?)null, false),
            (withoutIndexing.LastCheckedAt, withoutIndexing.LastSeenCommit, withoutIndexing.LastCheckFailure, withoutIndexing.LastCheckFailedAt, withoutIndexing.FailedAtLatestCommit));

        var first = await gateway.InvokeAsync(new ListRepositoryDirectoryRequest { Limit = 1 }, identity.Authority, Ct);
        Assert.NotNull(first.NextCursor);
        foreach (var request in new[] { new ListRepositoryDirectoryRequest { Query = "a", Cursor = first.NextCursor },
            new ListRepositoryDirectoryRequest { Status = RepositoryStatus.Failed, Cursor = first.NextCursor },
            new ListRepositoryDirectoryRequest { Build = RepositoryBuildState.Failed, Cursor = first.NextCursor },
            new ListRepositoryDirectoryRequest { Source = source, Cursor = first.NextCursor },
            new ListRepositoryDirectoryRequest { Sort = RepositoryDirectorySort.LastPublished, Cursor = first.NextCursor },
            new ListRepositoryDirectoryRequest { Archived = false, Cursor = first.NextCursor }, new ListRepositoryDirectoryRequest { Fork = true, Cursor = first.NextCursor },
            new ListRepositoryDirectoryRequest { Public = false, Cursor = first.NextCursor },
            new ListRepositoryDirectoryRequest { Sort = (RepositoryDirectorySort)9 }, new ListRepositoryDirectoryRequest { Cursor = "not-a-cursor" },
            new ListRepositoryDirectoryRequest { Limit = 101 }, new ListRepositoryDirectoryRequest { Source = Guid.Empty },
            new ListRepositoryDirectoryRequest { Status = (RepositoryStatus)99 }, new ListRepositoryDirectoryRequest { Build = (RepositoryBuildState)9 },
            new ListRepositoryDirectoryRequest { Permission = RepositoryPermissions.SecurityWrite } })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(request, identity.Authority, Ct))).Code);
    }

    // With CodeRead, the pages hold and the total counts only repositories whose code the caller can read, so a caller with security read on
    // others still gets full pages; a cursor continues only the listing it came from.
    [Fact]
    public async Task Code_readable_listing_pages_and_counts_only_code_readable_repositories()
    {
        await using var identity = await AccessTestData.AdministratorAsync();
        await using (var tenant = identity.TenantDb())
        {
            var repositories = new[] { "a", "b", "c", "d", "e", "f" }.Select(x => CatalogTestData.NewRepository(identity.Tenant, x)).ToArray();
            tenant.AddRange(repositories);
            await tenant.SaveChangesAsync(Ct);
            tenant.AddRange(repositories.Select((x, i) => new RepositoryActorGrant { TenantId = identity.Tenant, ActorId = identity.OtherActor,
                RepositoryId = x.RepositoryId, Role = i % 2 == 0 ? RepositoryRole.SecurityReader : RepositoryRole.Reader }));
            (await tenant.TenantAccessStates.SingleAsync(Ct)).Revision++;
            await tenant.SaveAuthorityAsync();
        }
        await using var transport = await AccessTransport.StartAsync(identity, TestOperations.Register);
        var gateway = transport.LocalCatalog;
        var member = identity.Authority with { ActorId = identity.OtherActor, ContinuityId = Guid.NewGuid() };

        var first = await gateway.InvokeAsync(new ListRepositoryDirectoryRequest { Permission = RepositoryPermissions.CodeRead, Limit = 2 }, member, Ct);
        Assert.Equal(["github.com/corfedo/b", "github.com/corfedo/d"], first.Repositories.Select(x => x.Name));
        Assert.Equal(3, first.Total);
        var second = await gateway.InvokeAsync(new ListRepositoryDirectoryRequest { Permission = RepositoryPermissions.CodeRead, Limit = 2, Cursor = first.NextCursor }, member, Ct);
        Assert.Equal(["github.com/corfedo/f"], second.Repositories.Select(x => x.Name));
        Assert.Equal((3L, (string?)null), (second.Total, second.NextCursor));
        Assert.All(first.Repositories.Concat(second.Repositories), x => Assert.True(x.CodeReadable));

        var identifiable = await gateway.InvokeAsync(new ListRepositoryDirectoryRequest { Limit = 2 }, member, Ct);
        Assert.Equal(["github.com/corfedo/a", "github.com/corfedo/b"], identifiable.Repositories.Select(x => x.Name));
        Assert.Equal(6, identifiable.Total);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(async () => await gateway.InvokeAsync(
            new ListRepositoryDirectoryRequest { Permission = RepositoryPermissions.CodeRead, Limit = 2, Cursor = identifiable.NextCursor }, member, Ct))).Code);
    }
}
