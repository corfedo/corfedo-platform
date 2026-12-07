using Corfedo.Contracts.Search;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Reads;
using Corfedo.Testing.Processes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Corfedo.Features.Search.Engine;

namespace Corfedo.Features.Tests.Search.EndToEnd;

internal static class MultiRepositorySearchScenario
{
    private static readonly (long Id, string Name, string Commit)[] Additional =
    [
        (417862, "octokit/octokit.rb", "6d02a4b506aaf6a6b6b1a04e065dd23c697275ce"),
        (711976, "octokit/octokit.js", "bc34deaf357486594c41f167c05921d16e6aabe9")
    ];
    public static async Task<object> ReadAsync(ForgeTestFixture forge, long original, long[] additional)
    {
        var ids = additional.Prepend(original).Order().ToArray();
        PreparedCodeRead read = null!;
        await Eventual.UntilAsync(async () =>
        {
            await using var db = forge.Identity.TenantDb();
            if (await db.RepositoryPublications.CountAsync(x => ids.Contains(x.RepositoryId) && x.ServingBuildId != null) != 3) return false;
            read = await forge.GatewayReads.PrepareAsync(new() { RepositoryIds = ids });
            return read.Repositories.All(x => x.Replicas.Count == 1)
                && read.Repositories.SelectMany(x => x.Replicas).Select(x => x.Node.NodeId).Distinct().Count() == 2;
        }, "three real served repositories distributed over two search nodes", TimeSpan.FromSeconds(90));
        using var budget = new ReadBudget(new(), null, null, default);
        var selector = forge.GatewayServices.GetRequiredService<ReplicaSelector>();
        var plan = SearchExecutionGroups.Create(read, selector, budget, new TreeSearch(new() { MatchAll = new() }, new() { PageSize = 20 }));
        Assert.Equal(2, plan.Groups.Count); Assert.Empty(plan.UnavailableRepositories);
        Assert.Equal(ids, plan.Groups.SelectMany(x => x.Builds).Select(x => x.RepositoryId).Order());
        Assert.All(plan.Groups, group => Assert.NotEmpty(group.EligibleReplicas(read)));
        var scopes = new[]
        {
            new SearchScope { Repositories = [new RepositoryGlobSelector { Pattern = "octokit/*" }] },
            new SearchScope { Repositories = Additional.Select(x => (RepositorySelector)new RepositoryNameSelector { Name = x.Name })
                .Prepend(new RepositoryNameSelector { Name = "octokit/octokit.net" }).ToArray() }
        };
        var query = new SearchCodeRequest { Query = "file:(?:^|/)README[^/]*$", Options = new() { PageSize = 100, SnippetBytes = 0 } };
        ulong workBudget = 0;
        foreach (var remote in new[] { false, true })
        {
            var gateway = forge.Search(remote);
            foreach (var scope in scopes)
            {
                var page = (await gateway.InvokeAsync(query with { Scope = scope }, forge.Identity.Authority)).Page;
                Assert.True(page.Status == CodeSearchStatus.Complete, System.Text.Json.JsonSerializer.Serialize(new
                { remote, page.Status, page.Coverage, page.Repositories, page.Execution, page.ScopeReduced, page.OutputTruncated }));
                Assert.Equal(3, page.Coverage.Complete);
                Assert.Equal(ids.Count(), page.Scope!.IncludedCount);
                Assert.Equal(ids, page.Results.Cast<CodeFileSearchResult>().Select(x => x.Source.RepositoryId).Distinct().Order());
            }
            // Only C# files declare this namespace, so the group serving octokit.net verifies far more candidates than the other group, whatever
            // the placement.
            var namespaceQuery = query with { Query = "\"namespace Octokit\"" };
            var groupWork = new List<ulong>();
            foreach (var group in plan.Groups)
            {
                var scope = new SearchScope { Repositories = group.Builds.Select(x => (RepositorySelector)new RepositoryIdSelector { RepositoryId = x.RepositoryId }).ToArray() };
                var complete = (await gateway.InvokeAsync(namespaceQuery with { Scope = scope }, forge.Identity.Authority)).Page;
                Assert.Equal(CodeSearchStatus.Complete, complete.Status);
                groupWork.Add(complete.Execution!.WorkUnits);
            }
            // The gateway gives each group half of min + max. The cheaper group completes on its half only when the costs are far apart,
            // because forked engine meters draw work in chunks and retained hits hold their output units, so a run needs more than it reports.
            // The expensive group stops on its work limit after committed results and returns its next, so it stays continuable: every
            // repository counts as complete, the page ends at that group's frontier before it fills, and the continuation reads the group on.
            Assert.True(groupWork.Min() > 0 && groupWork.Max() >= checked(groupWork.Min() * 3),
                "The two real execution groups must have strongly different work costs: " + string.Join(", ", groupWork));
            workBudget = checked(groupWork.Min() + groupWork.Max());
            var stopped = plan.Groups[groupWork.IndexOf(groupWork.Max())].Builds.Select(x => x.RepositoryId).ToHashSet();
            var limited = namespaceQuery with { Scope = scopes[0], Options = query.Options! with { MaximumWorkUnits = workBudget } };
            var first = (await gateway.InvokeAsync(limited, forge.Identity.Authority)).Page;
            Assert.True(first.Status == CodeSearchStatus.Complete && first.Coverage.Complete == 3 && first.Repositories.Count == 0
                && first.Execution!.PartialReasons.Contains(SearchPartialReason.WorkLimit) && first.Continuation is not null,
                System.Text.Json.JsonSerializer.Serialize(new { remote, groupWork, workBudget, first.Status, first.Coverage, first.Repositories, first.Execution,
                    Results = first.Results.Count, Continued = first.Continuation is not null }));
            Assert.True(first.Execution.WorkUnits <= workBudget);
            Assert.InRange(first.Results.Count, 1, query.Options!.PageSize!.Value - 1);
            var next = (await gateway.InvokeAsync(limited with { Continuation = first.Continuation }, forge.Identity.Authority)).Page;
            Assert.True(next.Status == CodeSearchStatus.Complete && next.Coverage.Complete == 3 && next.Execution!.WorkUnits <= workBudget,
                System.Text.Json.JsonSerializer.Serialize(new { remote, workBudget, next.Status, next.Coverage, next.Repositories, next.Execution }));
            Assert.Contains(next.Results, x => stopped.Contains(((CodeFileSearchResult)x).Source.RepositoryId));
            Assert.Empty(first.Results.Select(Identity).Intersect(next.Results.Select(Identity)));
        }
        return new { repositories = new[] { new { name = "octokit/octokit.net", commit = Corfedo.Testing.Hosting.EndToEnd.EngineIndexerFixture.RepositoryCommit } }
                .Concat(Additional.Select(x => new { name = x.Name, commit = x.Commit })).ToArray(), served = 3, nodes = 2, groups = plan.Groups.Count,
            no_node_covers_all_builds = true, glob_and_unqualified_names = true, work_limited_group_continues = true,
            work_budget = workBudget, placements = read.Repositories.Select(x => new { repository = x.RepositoryId, build = x.BuildId,
                node = Assert.Single(x.Replicas).Node.NodeId, shards = x.Shards.Count }).ToArray() };
    }
    private static string Identity(CodeSearchResult result)
    { var hit = Assert.IsType<CodeFileSearchResult>(result); return $"{hit.Source.Repository}@{hit.Source.Revision}:{hit.Path}"; }
}
