using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.History;
using Google.Protobuf;
using Grpc.Core;
using static Corfedo.Features.Tests.Search.Execution.RankingRoundsWorld;
using static Corfedo.Testing.Hosting.Search.SearchWorld;

namespace Corfedo.Features.Tests.Search.Execution;

[Trait("Category", "Integration")]
public sealed class RankingRoundsFlowTests
{
    // Every group answers ModuleStatistics; every group's RankModules carries every part in plan order; every group's Search carries
    // exactly its own modules of the cut with their ranks across groups and is otherwise the group's planned Search request with the
    // call's budget, and the merged page is the files of the best ranked modules in rank order. Each round takes its share of what the
    // previous round left, keeping half of it for failovers.
    [Theory]
    [InlineData(2)] [InlineData(3)]
    public async Task Rounds_rank_across_groups_and_each_group_searches_with_its_own_modules(int groups)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        using var budget = Budget(); using var admission = await Admission(f, budget);
        var ids = Enumerable.Range(1001, groups).Select(x => (long)x).ToArray(); var snapshot = Synthetic(await f.PrepareAsync(), groups);
        var plan = Plan(snapshot, f.Selector, budget, Strategy()).WithDiagnostics(); Assert.True(plan.RunsRankingRounds);
        using var execution = await ExecuteAsync(f, plan, snapshot, budget, admission);
        var page = execution.Finish(snapshot);
        Assert.Equal(GatewayRankingRoundsOutcome.Ranked, execution.RankingRoundsOutcome);

        var repositories = ids.Select(x => (ulong)x).ToArray(); var count = (ulong)groups; var cut = Cut(repositories);
        Assert.Equal(groups == 2 ? 2 * ModulesPerRepository : EngineLimits.MaxRankedModules, cut.Count);
        var statistics = Sent(x => x.StatisticsRequests, f).ToArray();
        Assert.Equal(repositories, statistics.Select(Repository).Order());
        Assert.All(statistics, x => Assert.Equal(1000 / (2 * count), x.Budget.MaxWorkUnits));
        var ranks = Sent(x => x.RankRequests, f).ToArray();
        Assert.Equal(repositories, ranks.Select(Repository).Order());
        Assert.All(ranks, x => Assert.Equal(repositories, x.Statistics.Select(part => part.Modules)));
        Assert.All(ranks, x => Assert.Equal((1000 - 10 * count) / (2 * count), x.Budget.MaxWorkUnits));
        var searches = Sent(x => x.Requests, f).ToArray();
        Assert.Equal(repositories, searches.Select(Repository).Order());
        Assert.All(searches, x => Assert.Equal(Ranking(cut, [Repository(x)]), Supplied(x)));
        Assert.All(searches, x => Assert.Equal(Planned(plan, snapshot, x), x));
        Assert.All(searches, x => Assert.Equal((1000 - 20 * count) / count, x.Budget.MaxWorkUnits));

        Assert.Equal(cut.Take(20), page.Results.Select(x => (x.File.Position.RepositoryId, x.File.File.Path[..3])));
        Assert.Equal(Enumerable.Range(0, 20).Select(x => (uint)x), page.Results.Select(x => EngineOrderKeys.ModuleRankOf(x.File.Order)));
        Assert.Equal(1000 - 30 * count, budget.RemainingWorkUnits);
        Assert.All(snapshot.Repositories[0].Replicas, x => Assert.Equal(0, f.Selector.Load(x.Node)));

        // Each group's attempts are kept per round, beside its search attempts, in plan order.
        Assert.Equal(Enumerable.Range(0, groups), execution.Groups.Select(x => x.Index));
        Assert.All(execution.Groups, x => Assert.Equal(SearchAttemptOutcome.Ok, Assert.Single(x.Attempts).Outcome));
        Assert.All(execution.Groups, x => Assert.Equal([(ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.Ok), (ModuleRankingRound.Rank, 1, SearchAttemptOutcome.Ok)],
            Rounds(x)));
    }

    // The statistics round asks the groups in batches of ConcurrentGroups in plan order, here 1001-1002, 1003-1004 and 1005: the calls of
    // a batch are in flight together, never more than the batch, and a batch starts only after every call of the one before answered.
    // A group lost in a batch does not end the round: every later group is asked once, and the rank round runs over the groups that
    // answered.
    [Fact]
    public async Task The_statistics_round_asks_every_group_in_batches_and_continues_after_a_loss()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        // Each call is logged when it starts and when it answers, waits for the rest of its batch and then stays in flight long enough
        // for a call of a later batch to arrive.
        var gate = new Lock(); var calls = new List<(bool Started, ulong Repository)>(); var running = 0; var most = 0;
        int[] arrived = [0, 0, 0];
        TaskCompletionSource[] full = [.. Enumerable.Range(0, 3).Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))];
        foreach (var state in new[] { f.First, f.Second })
        {
            var statistics = state.OnStatistics!;
            state.OnStatistics = async (request, context) =>
            {
                var repository = Repository(request); var batch = (int)(repository - 1001) / 2;
                lock (gate) { calls.Add((true, repository)); most = Math.Max(most, ++running); }
                if (Interlocked.Increment(ref arrived[batch]) == (batch == 2 ? 1 : 2)) full[batch].TrySetResult();
                await full[batch].Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
                lock (gate) { calls.Add((false, repository)); running--; }
                if (repository == 1002) throw new RpcException(new(StatusCode.Internal, "Controlled engine failure."));
                return await statistics(request, context);
            };
        }
        using var budget = Budget(); using var admission = await Admission(f, budget);
        var snapshot = Synthetic(await f.PrepareAsync(), 5);
        var plan = Plan(snapshot, f.Selector, budget, Strategy());
        using var execution = await ExecuteAsync(f, plan, snapshot, budget, admission, new() { ConcurrentGroups = 2 });
        var page = execution.Finish(snapshot);

        Assert.Equal(new ulong[] { 1001, 1002, 1003, 1004, 1005 }, Sent(x => x.StatisticsRequests, f).Select(Repository).Order());
        Assert.Equal(2, most);
        // Two starts and two answers of 1001 and 1002, then of 1003 and 1004, then the start and answer of 1005.
        Assert.Equal([true, true, false, false, true, true, false, false, true, false], calls.Select(x => x.Started));
        Assert.Equal([1001ul, 1001, 1002, 1002, 1003, 1003, 1004, 1004, 1005, 1005], calls.Select(x => x.Repository).Chunk(4).SelectMany(x => x.Order()));
        Assert.Equal(GatewayRankingRoundsOutcome.Ranked, execution.RankingRoundsOutcome);
        var corpus = new ulong[] { 1001, 1003, 1004, 1005 };
        var ranks = Sent(x => x.RankRequests, f).ToArray();
        Assert.Equal(corpus, ranks.Select(Repository).Order()); Assert.All(ranks, x => Assert.Equal(corpus, x.Statistics.Select(part => part.Modules)));
        var cut = Cut(corpus); var searches = Sent(x => x.Requests, f).ToArray();
        Assert.Equal(corpus, searches.Select(Repository).Order()); Assert.All(searches, x => Assert.Equal(Ranking(cut, [Repository(x)]), Supplied(x)));
        var lost = page.Progress.Single(x => x.GroupId == plan.Work[1].Group.Id);
        Assert.Equal((SearchGroupState.Unavailable, SearchCallFailure.EngineFailure), (lost.State, lost.Failure));
        Assert.Equal(4, page.Progress.Count(x => x.State != SearchGroupState.Unavailable));
    }

    // A search runs one wave of Search without a supplied ranking when one of its replicas does not serve the rounds (the read's whole
    // scope then goes to every group), when it has one group, for a repository projection and when its query cannot have a module text.
    // In the rounds mode a group's request carries the group's repositories as its scope: the one group here holds 1001 and 1002 of a
    // read whose 1003 has no replica. Every sent request is the group's planned Search request with the call's budget.
    [Theory]
    [InlineData("old-node")] [InlineData("one-group")] [InlineData("repositories")] [InlineData("no-module-text")]
    public async Task One_wave_searches_without_a_ranking_when_the_rounds_do_not_apply(string shape)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        using var budget = Budget(100_000); using var admission = await Admission(f, budget);
        var real = await f.PrepareAsync();
        var groups = shape == "one-group" ? 1 : 2;
        var snapshot = Synthetic(real, shape == "one-group" ? 3 : 2);
        if (shape == "one-group")
            snapshot = snapshot with { Repositories = [.. snapshot.Repositories.Select(route => route.RepositoryId == 1003 ? route with { Replicas = [] } : route)] };
        var strategy = shape switch
        {
            "repositories" => Strategy(SearchResultType.Repository),
            "no-module-text" => new TreeSearch(new() { Literal = new() { Text = "needle" } }, Strategy().Options),
            _ => Strategy()
        };
        SearchExecutionPlan plan;
        if (shape == "old-node")
        {
            // 1001 is served by call-a only and 1002 by call-b only, as a node of the previous release.
            snapshot = snapshot with { Repositories = [.. snapshot.Repositories.Select(route => route with { Replicas = [.. route.Replicas
                .Where(x => x.Node.NodeId == (route.RepositoryId == 1001 ? "call-a" : "call-b"))
                .Select(x => x.Node.NodeId == "call-b" ? x with { Node = x.Node with { ServesRankingRounds = false } } : x)] })] };
            plan = SearchExecutionGroups.Create(snapshot, f.Selector, budget, strategy);
            Assert.False(plan.RoundsMode);
        }
        else plan = shape == "one-group" ? SearchExecutionGroups.Create(snapshot, f.Selector, budget, strategy) : Plan(snapshot, f.Selector, budget, strategy);
        Assert.Equal(groups, plan.Groups.Count); Assert.False(plan.RunsRankingRounds);
        if (shape == "one-group")
        {
            Assert.True(plan.RoundsMode); Assert.Equal([1003L], plan.UnavailableRepositories);
            Assert.Equal([1001L, 1002], plan.Groups[0].Builds.Select(x => x.RepositoryId));
        }
        using var execution = await ExecuteAsync(f, plan, snapshot, budget, admission);
        var page = execution.Finish(snapshot);

        Assert.Equal(GatewayRankingRoundsOutcome.None, execution.RankingRoundsOutcome);
        Assert.Empty(Sent(x => x.StatisticsRequests, f)); Assert.Empty(Sent(x => x.RankRequests, f));
        var searches = Sent(x => x.Requests, f).ToArray(); Assert.Equal(groups, searches.Length);
        Assert.All(searches, x => Assert.Null(x.ModuleRanking));
        Assert.All(searches, x => Assert.Equal(Planned(plan, snapshot, x), x));
        var scope = snapshot.Repositories.Select(x => (ulong)x.RepositoryId).ToArray();
        Assert.All(searches, x => Assert.Equal(shape switch { "old-node" => scope, "one-group" => [1001ul, 1002], _ => [Repository(x)] }, x.Scope.RepositoryIds));
        // Every file page ends at its result, so the merged page ends at the first; a repository page is the last.
        Assert.Equal(shape == "repositories" ? groups : 1, page.Results.Count);
    }

    // Only a search with a supplied ranking checks the page's ranking statement: a page of one wave is merged whether it states none,
    // as from a node of the previous release, or the node's own.
    [Theory]
    [InlineData(ModuleRankingSource.Unspecified)] [InlineData(ModuleRankingSource.Node)]
    public async Task One_wave_merges_a_page_without_the_supplied_ranking_statement(ModuleRankingSource source)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register);
        f.First.OnCall = f.Second.OnCall = (request, _) => { var response = Page(request); response.Page.ModuleRanking = source; return Task.FromResult(response); };
        using var budget = Budget(); using var admission = await Admission(f, budget);
        var snapshot = Synthetic(await f.PrepareAsync(), 2);
        var plan = Plan(snapshot, f.Selector, budget, Strategy()); Assert.Equal(2, plan.Groups.Count); Assert.False(plan.RunsRankingRounds);
        using var execution = await ExecuteAsync(f, plan, snapshot, budget, admission);
        var page = execution.Finish(snapshot);
        var searches = Sent(x => x.Requests, f).ToArray(); Assert.Equal(2, searches.Length); Assert.All(searches, x => Assert.Null(x.ModuleRanking));
        Assert.Equal(2, page.Progress.Count); Assert.DoesNotContain(page.Progress, x => x.State == SearchGroupState.Unavailable);
        Assert.Single(page.Results);
    }

    // Statistics parts without a term from every group mean the query has no module text: no RankModules is sent and every group searches
    // with an empty supplied ranking, so no node ranks modules of its own.
    [Fact]
    public async Task Parts_without_terms_skip_the_rank_round_and_supply_an_empty_ranking()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f, terms: false);
        using var budget = Budget(); using var admission = await Admission(f, budget);
        var snapshot = Synthetic(await f.PrepareAsync(), 2);
        using var execution = await ExecuteAsync(f, Plan(snapshot, f.Selector, budget, Strategy()), snapshot, budget, admission);
        var page = execution.Finish(snapshot);
        Assert.Equal(2, Sent(x => x.StatisticsRequests, f).Count()); Assert.Empty(Sent(x => x.RankRequests, f));
        var searches = Sent(x => x.Requests, f).ToArray(); Assert.Equal(2, searches.Length);
        Assert.All(searches, x => { Assert.NotNull(x.ModuleRanking); Assert.Empty(x.ModuleRanking.Modules); });
        Assert.Empty(page.Results); Assert.All(page.Progress, x => Assert.Equal(SearchGroupState.CompleteExhausted, x.State));
        Assert.Equal(GatewayRankingRoundsOutcome.Ranked, execution.RankingRoundsOutcome);
    }

    // Statistics parts that differ in ranking revision, terms digest or term count, as during a rolling update to a release that changes
    // module scoring, would make every node reject the rank request: no RankModules is sent and every group that answered searches once
    // without a supplied ranking, and its page with the node's own ranking statement is merged. A group without a statistics answer stays
    // out of the search and is reported unavailable.
    [Theory]
    [InlineData("revision")] [InlineData("digest")] [InlineData("terms")]
    public async Task Parts_that_differ_skip_the_rank_round_and_search_without_a_ranking(string difference)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        foreach (var state in new[] { f.First, f.Second })
        {
            var statistics = state.OnStatistics!;
            state.OnStatistics = async (request, context) =>
            {
                if (Repository(request) == 1003) throw new RpcException(new(StatusCode.Internal, "Controlled engine failure."));
                var response = await statistics(request, context);
                var part = response.Statistics.Statistics;
                if (Repository(request) == 1002)
                {
                    if (difference == "revision") part.Revision = 2;
                    if (difference == "digest") part.TermsDigest = ByteString.CopyFrom([.. Enumerable.Repeat((byte)1, 32)]);
                    if (difference == "terms") part.DocumentFrequencies.Add(new ulong[] { 1, 1, 1, 1 });
                }
                return response;
            };
        }
        using var budget = Budget(); using var admission = await Admission(f, budget);
        var snapshot = Synthetic(await f.PrepareAsync(), 3);
        var plan = Plan(snapshot, f.Selector, budget, Strategy()).WithDiagnostics();
        using var execution = await ExecuteAsync(f, plan, snapshot, budget, admission);
        var page = execution.Finish(snapshot);

        Assert.Equal(GatewayRankingRoundsOutcome.PartsDiffered, execution.RankingRoundsOutcome);
        Assert.Equal(3, Sent(x => x.StatisticsRequests, f).Count()); Assert.Empty(Sent(x => x.RankRequests, f));
        var searches = Sent(x => x.Requests, f).ToArray();
        Assert.Equal(new ulong[] { 1001, 1002 }, searches.Select(Repository).Order());
        Assert.All(searches, x => { Assert.Null(x.ModuleRanking); Assert.Equal([Repository(x)], x.Scope.RepositoryIds); });
        // Every file page ends at its result, so the merged page ends at the first.
        Assert.Single(page.Results);
        foreach (var work in plan.Work)
        {
            var progress = page.Progress.Single(x => x.GroupId == work.Group.Id);
            if (work.Group.Builds[0].RepositoryId == 1003)
                Assert.Equal((SearchGroupState.Unavailable, SearchCallFailure.EngineFailure), (progress.State, progress.Failure));
            else Assert.NotEqual(SearchGroupState.Unavailable, progress.State);
        }
        Assert.Equal(2, execution.RepositoriesSearched());
        Assert.Equal([0, 1, 2], execution.Groups.Select(x => x.Index));
        Assert.All(new ulong[] { 1001, 1002 }, repository =>
        {
            var group = Diagnosed(execution, plan, repository);
            Assert.Equal([(ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.Ok)], Rounds(group)); Assert.Equal(SearchAttemptOutcome.Ok, Assert.Single(group.Attempts).Outcome);
        });
        var lost = Diagnosed(execution, plan, 1003);
        Assert.Equal([(ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.EngineFailure)], Rounds(lost)); Assert.Empty(lost.Attempts);
    }
}
