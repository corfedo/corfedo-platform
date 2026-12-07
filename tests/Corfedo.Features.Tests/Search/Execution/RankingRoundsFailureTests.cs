using System.Runtime.CompilerServices;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.History;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Reads;
using Grpc.Core;
using static Corfedo.Features.Tests.Search.Execution.RankingRoundsWorld;
using static Corfedo.Testing.Hosting.Search.SearchWorld;

namespace Corfedo.Features.Tests.Search.Execution;

[Trait("Category", "Integration")]
public sealed class RankingRoundsFailureTests
{
    // A group's rank call goes to the node that answered its statistics, also after a failover: here the statistics fail over to the
    // other replica, which then takes the rank call although every primary would select the first, and the search call, which selects
    // among the replicas, goes back to the first.
    [Fact]
    public async Task A_rank_call_goes_to_the_replica_that_answered_the_statistics_after_a_failover()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        var (read, failing) = await TwoServedRepositoriesAsync(f);
        var statistics = f.First.OnStatistics!;
        f.First.OnStatistics = (request, context) => Repository(request) == failing ? throw TransportFailure() : statistics(request, context);
        using var budget = Budget(); using var admission = await Admission(f, budget);
        using var preferFirst = PreferFirst(f, read);
        var plan = Plan(read, f.Selector, budget, Strategy()).WithDiagnostics();
        using var execution = await ExecuteAsync(f, plan, read, budget, admission);
        execution.Finish(read);

        Assert.Single(f.First.StatisticsRequests, x => Repository(x) == failing); Assert.Single(f.Second.StatisticsRequests, x => Repository(x) == failing);
        Assert.Single(f.Second.RankRequests, x => Repository(x) == failing); Assert.DoesNotContain(f.First.RankRequests, x => Repository(x) == failing);
        Assert.Single(f.First.Requests, x => Repository(x) == failing); Assert.DoesNotContain(f.Second.Requests, x => Repository(x) == failing);
        var rounds = Diagnosed(execution, plan, failing).Rounds!;
        Assert.Equal([(ModuleRankingRound.Statistics, 1), (ModuleRankingRound.Rank, 1)], rounds.Select(x => (x.Round, x.Pass)));
        Assert.Equal([(ModuleRankingRound.Statistics, "call-a", SearchAttemptOutcome.Unavailable), (ModuleRankingRound.Statistics, "call-b", SearchAttemptOutcome.Ok),
            (ModuleRankingRound.Rank, "call-b", SearchAttemptOutcome.Ok)], rounds.SelectMany(x => x.Attempts.Select(a => (x.Round, a.NodeId!, a.Outcome))));
        // The other group's statistics and rank calls both went to the first replica.
        Assert.Single(f.First.StatisticsRequests, x => Repository(x) != failing); Assert.Single(f.First.RankRequests, x => Repository(x) != failing);
        Assert.DoesNotContain(f.Second.RankRequests, x => Repository(x) != failing);
    }

    // A group without a statistics answer leaves the ranking corpus: it gets no RankModules, its part is in no other group's request,
    // it is not searched and it is reported unavailable with its failure. The others rank and search over the corpus without it.
    [Fact]
    public async Task A_group_lost_in_the_statistics_round_is_unavailable_and_not_searched()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        foreach (var state in new[] { f.First, f.Second })
        {
            var statistics = state.OnStatistics!;
            state.OnStatistics = (request, context) => Repository(request) == 1002 ? throw EngineFailure() : statistics(request, context);
        }
        var (execution, page, plan) = await RunAsync(f, 3);
        using var _ = execution;

        Assert.Equal(GatewayRankingRoundsOutcome.Ranked, execution.RankingRoundsOutcome);
        Assert.Equal(3, Sent(x => x.StatisticsRequests, f).Count());
        var ranks = Sent(x => x.RankRequests, f).ToArray();
        Assert.Equal(new ulong[] { 1001, 1003 }, ranks.Select(Repository).Order()); Assert.All(ranks, x => Assert.Equal([1001ul, 1003], x.Statistics.Select(p => p.Modules)));
        var cut = Cut([1001, 1003]); var searches = Sent(x => x.Requests, f).ToArray();
        Assert.Equal(new ulong[] { 1001, 1003 }, searches.Select(Repository).Order()); Assert.All(searches, x => Assert.Equal(Ranking(cut, [Repository(x)]), Supplied(x)));
        Assert.Equal(cut.Take(20), page.Results.Select(x => (x.File.Position.RepositoryId, x.File.File.Path[..3])));
        AssertLost(page, plan, [1002], SearchCallFailure.EngineFailure);
        Assert.Equal(2, execution.RepositoriesSearched());
        var lost = Diagnosed(execution, plan, 1002);
        Assert.Equal([(ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.EngineFailure)], Rounds(lost)); Assert.Empty(lost.Attempts);
        Assert.All(new ulong[] { 1001, 1003 }, repository => Assert.Equal([(ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.Ok),
            (ModuleRankingRound.Rank, 1, SearchAttemptOutcome.Ok)], Rounds(Diagnosed(execution, plan, repository))));
    }

    // A group that remains alone in the ranking corpus after the statistics round gets no RankModules and searches without a supplied
    // ranking, so its node ranks its own pinned builds as in a search planned over one group.
    [Fact]
    public async Task A_group_alone_after_the_statistics_round_searches_without_a_ranking()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        foreach (var state in new[] { f.First, f.Second })
        {
            var statistics = state.OnStatistics!;
            state.OnStatistics = (request, context) => Repository(request) == 1002 ? throw EngineFailure() : statistics(request, context);
        }
        var (execution, page, plan) = await RunAsync(f, 2);
        using var _ = execution;

        Assert.Equal(GatewayRankingRoundsOutcome.FewerThanTwoGroups, execution.RankingRoundsOutcome);
        Assert.Equal(2, Sent(x => x.StatisticsRequests, f).Count()); Assert.Empty(Sent(x => x.RankRequests, f));
        var search = Assert.Single(Sent(x => x.Requests, f));
        Assert.Equal(1001ul, Repository(search)); Assert.Null(search.ModuleRanking); Assert.Equal([1001ul], search.Scope.RepositoryIds);
        Assert.Equal(1001ul, Assert.Single(page.Results).File.Position.RepositoryId);
        AssertLost(page, plan, [1002], SearchCallFailure.EngineFailure);
        var alone = Diagnosed(execution, plan, 1001);
        Assert.Equal([(ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.Ok)], Rounds(alone));
        Assert.Equal(SearchAttemptOutcome.Ok, Assert.Single(alone.Attempts).Outcome);
    }

    // A group without a rank answer leaves the corpus, and since its part is in every other group's scores the pass is discarded: the
    // rank round runs again over the remaining groups with their parts only, and they search with the ranking of that pass. A pass ends
    // at the batch that lost a group, so later batches first run in the next pass.
    [Theory]
    [InlineData(16)] [InlineData(1)]
    public async Task A_group_lost_in_the_rank_round_discards_the_pass(int concurrentGroups)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        foreach (var state in new[] { f.First, f.Second })
        {
            var rank = state.OnRank!;
            state.OnRank = (request, context) => Repository(request) == 1002 ? throw EngineFailure() : rank(request, context);
        }
        var (execution, page, plan) = await RunAsync(f, 3, new() { ConcurrentGroups = concurrentGroups });
        using var _ = execution;

        var ranks = Sent(x => x.RankRequests, f).ToArray();
        Assert.Equal(concurrentGroups == 1 ? new ulong[] { 1001, 1002 } : [1001, 1002, 1003], ranks.Where(x => x.Statistics.Count == 3).Select(Repository).Order());
        var second = ranks.Where(x => x.Statistics.Count == 2).ToArray();
        Assert.Equal(new ulong[] { 1001, 1003 }, second.Select(Repository).Order()); Assert.All(second, x => Assert.Equal([1001ul, 1003], x.Statistics.Select(p => p.Modules)));
        var cut = Cut([1001, 1003]); var searches = Sent(x => x.Requests, f).ToArray();
        Assert.Equal(new ulong[] { 1001, 1003 }, searches.Select(Repository).Order()); Assert.All(searches, x => Assert.Equal(Ranking(cut, [Repository(x)]), Supplied(x)));
        AssertLost(page, plan, [1002], SearchCallFailure.EngineFailure);
        // With one group per batch the first pass ends at the lost group, so the last group first ranks in the second pass.
        Assert.Equal([(ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.Ok), (ModuleRankingRound.Rank, 1, SearchAttemptOutcome.Ok),
            (ModuleRankingRound.Rank, 2, SearchAttemptOutcome.Ok)], Rounds(Diagnosed(execution, plan, 1001)));
        var lost = Diagnosed(execution, plan, 1002);
        Assert.Equal([(ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.Ok), (ModuleRankingRound.Rank, 1, SearchAttemptOutcome.EngineFailure)], Rounds(lost));
        Assert.Empty(lost.Attempts);
        Assert.Equal(concurrentGroups == 1 ? [(ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.Ok), (ModuleRankingRound.Rank, 2, SearchAttemptOutcome.Ok)]
            : [(ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.Ok), (ModuleRankingRound.Rank, 1, SearchAttemptOutcome.Ok), (ModuleRankingRound.Rank, 2, SearchAttemptOutcome.Ok)],
            Rounds(Diagnosed(execution, plan, 1003)));
    }

    // A rank pass runs only while at least two groups remain in the corpus. Of three groups, one lost in the first pass leaves two, which
    // rank again with their parts; two lost, in one pass or one in each, leave a group alone, which gets no further RankModules and
    // searches without a supplied ranking.
    [Theory]
    [InlineData(1, 16)] [InlineData(2, 16)] [InlineData(2, 1)]
    public async Task Rank_passes_run_while_two_groups_remain(int lost, int concurrentGroups)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        var failing = lost == 1 ? new ulong[] { 1002 } : [1002, 1003];
        foreach (var state in new[] { f.First, f.Second })
        {
            var rank = state.OnRank!;
            state.OnRank = (request, context) => failing.Contains(Repository(request)) ? throw EngineFailure() : rank(request, context);
        }
        var (execution, page, plan) = await RunAsync(f, 3, new() { ConcurrentGroups = concurrentGroups });
        using var _ = execution;

        var ranks = Sent(x => x.RankRequests, f).ToArray(); var searches = Sent(x => x.Requests, f).ToArray();
        Assert.DoesNotContain(ranks, x => x.Statistics.Count == 1);
        AssertLost(page, plan, failing, SearchCallFailure.EngineFailure);
        Assert.Equal(lost == 1 ? GatewayRankingRoundsOutcome.Ranked : GatewayRankingRoundsOutcome.FewerThanTwoGroups, execution.RankingRoundsOutcome);
        if (lost == 1)
        {
            Assert.Equal(new ulong[] { 1001, 1003 }, ranks.Where(x => x.Statistics.Count == 2).Select(Repository).Order());
            var cut = Cut([1001, 1003]);
            Assert.Equal(new ulong[] { 1001, 1003 }, searches.Select(Repository).Order()); Assert.All(searches, x => Assert.Equal(Ranking(cut, [Repository(x)]), Supplied(x)));
            return;
        }
        var search = Assert.Single(searches);
        Assert.Equal(1001ul, Repository(search)); Assert.Null(search.ModuleRanking);
        // With one group per batch 1002 is lost in the first pass and 1003 in the second.
        Assert.Equal(concurrentGroups == 1 ? new ulong[] { 1001, 1003 } : [], ranks.Where(x => x.Statistics.Count == 2).Select(Repository).Order());
        var alone = Diagnosed(execution, plan, 1001);
        Assert.Equal(concurrentGroups == 1 ? [(ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.Ok), (ModuleRankingRound.Rank, 1, SearchAttemptOutcome.Ok),
            (ModuleRankingRound.Rank, 2, SearchAttemptOutcome.Ok)] : [(ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.Ok), (ModuleRankingRound.Rank, 1, SearchAttemptOutcome.Ok)],
            Rounds(alone));
        Assert.Equal(SearchAttemptOutcome.Ok, Assert.Single(alone.Attempts).Outcome);
    }

    // The diagnostics list every planned group once, in plan order with its position in the plan as its index, whenever it left the
    // ranking corpus: here the second of four groups is lost in the statistics round and the third in the first rank pass. Each group has
    // its attempts in every round and pass it took part in; only the groups that stayed in the corpus have a search attempt.
    [Fact]
    public async Task Diagnostics_list_every_planned_group_in_plan_order_whichever_round_it_left()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        foreach (var state in new[] { f.First, f.Second })
        {
            var statistics = state.OnStatistics!; var rank = state.OnRank!;
            state.OnStatistics = (request, context) => Repository(request) == 1002 ? throw EngineFailure() : statistics(request, context);
            state.OnRank = (request, context) => Repository(request) == 1003 ? throw EngineFailure() : rank(request, context);
        }
        var (execution, page, plan) = await RunAsync(f, 4);
        using var _ = execution;

        AssertLost(page, plan, [1002, 1003], SearchCallFailure.EngineFailure);
        Assert.Equal(new ulong[] { 1001, 1002, 1003, 1004 }, plan.Work.Select(x => (ulong)x.Group.Builds[0].RepositoryId));
        var groups = execution.Groups;
        Assert.Equal([0, 1, 2, 3], groups.Select(x => x.Index)); Assert.All(groups, x => Assert.Equal(1, x.Repositories));
        (ModuleRankingRound, int, SearchAttemptOutcome)[] ranked = [(ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.Ok),
            (ModuleRankingRound.Rank, 1, SearchAttemptOutcome.Ok), (ModuleRankingRound.Rank, 2, SearchAttemptOutcome.Ok)];
        Assert.Equal(ranked, Rounds(groups[0])); Assert.Equal(SearchAttemptOutcome.Ok, Assert.Single(groups[0].Attempts).Outcome);
        Assert.Equal([(ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.EngineFailure)], Rounds(groups[1])); Assert.Empty(groups[1].Attempts);
        Assert.Equal([(ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.Ok), (ModuleRankingRound.Rank, 1, SearchAttemptOutcome.EngineFailure)],
            Rounds(groups[2]));
        Assert.Empty(groups[2].Attempts);
        Assert.Equal(ranked, Rounds(groups[3])); Assert.Equal(SearchAttemptOutcome.Ok, Assert.Single(groups[3].Attempts).Outcome);
    }

    // A statistics part a node would reject in a RankModules request fails only the group that sent it, without a failover: of another
    // shape, with a document frequency over its module count, or with a name match of a repository another group pins. It leaves the
    // ranking corpus and is reported rejected, its part is in no other group's request, and the others rank and search over the corpus
    // without it.
    [Theory]
    [InlineData("shape")] [InlineData("over-modules")] [InlineData("other-group-name")]
    public async Task A_statistics_part_a_node_would_reject_fails_only_its_group(string rule)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        foreach (var state in new[] { f.First, f.Second })
        {
            var statistics = state.OnStatistics!;
            state.OnStatistics = async (request, context) =>
            {
                var response = await statistics(request, context);
                var part = response.Statistics.Statistics;
                if (Repository(request) == 1002)
                {
                    if (rule == "shape") part.DocumentFrequencies.Add(Enumerable.Repeat(1ul, 5));
                    if (rule == "over-modules") part.DocumentFrequencies[0] = part.FieldTokens[0] = part.Modules + 1;
                    if (rule == "other-group-name") part.Names.Add(new RepositoryNameMatch { RepositoryId = 1003, Covered = 1 });
                }
                return response;
            };
        }
        var (execution, page, plan) = await RunAsync(f, 3);
        using var _ = execution;

        Assert.Single(Sent(x => x.StatisticsRequests, f), x => Repository(x) == 1002);
        var ranks = Sent(x => x.RankRequests, f).ToArray();
        Assert.Equal(new ulong[] { 1001, 1003 }, ranks.Select(Repository).Order()); Assert.All(ranks, x => Assert.Equal([1001ul, 1003], x.Statistics.Select(p => p.Modules)));
        var cut = Cut([1001, 1003]); var searches = Sent(x => x.Requests, f).ToArray();
        Assert.Equal(new ulong[] { 1001, 1003 }, searches.Select(Repository).Order()); Assert.All(searches, x => Assert.Equal(Ranking(cut, [Repository(x)]), Supplied(x)));
        Assert.Equal(cut.Take(20), page.Results.Select(x => (x.File.Position.RepositoryId, x.File.File.Path[..3])));
        AssertLost(page, plan, [1002], SearchCallFailure.Rejected);
        Assert.Equal(2, execution.RepositoriesSearched());
        Assert.Equal(GatewayRankingRoundsOutcome.Ranked, execution.RankingRoundsOutcome);
        Assert.Equal([(ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.Rejected)], Rounds(Diagnosed(execution, plan, 1002)));
    }

    // A rank answer the gateway rejects fails only its group, like a group lost in the rank round, and does not end the rank round as a
    // node's rejection of the request does: here a candidate list that names the group's best module a second time under a higher score,
    // so that both would reach the cut, an answer with a partial reason and one that spent more work than allocated. The pass is
    // discarded and the rank round runs again over the remaining groups with their parts only, which search with the ranking of that pass.
    [Theory]
    [InlineData("named-twice")] [InlineData("partial")] [InlineData("over-allocation")]
    public async Task A_rank_answer_the_gateway_rejects_fails_only_its_group(string shape)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        var best = Cut([1002])[0].Directory;
        foreach (var state in new[] { f.First, f.Second })
        {
            var rank = state.OnRank!;
            state.OnRank = async (request, context) =>
            {
                var response = await rank(request, context);
                if (Repository(request) != 1002) return response;
                if (shape == "named-twice") response.Candidates.Modules.Insert(0, new RankedModule { Order = EngineOrderKeys.Modules(20_000, 1002, best) });
                if (shape == "partial") response.Candidates.Execution.PartialReasons.Add(PartialReason.WorkLimit);
                if (shape == "over-allocation") response.Candidates.Execution.WorkUnits = request.Budget.MaxWorkUnits + 1;
                return response;
            };
        }
        var (execution, page, plan) = await RunAsync(f, 3);
        using var _ = execution;

        Assert.Equal(GatewayRankingRoundsOutcome.Ranked, execution.RankingRoundsOutcome);

        var ranks = Sent(x => x.RankRequests, f).ToArray();
        Assert.Equal(new ulong[] { 1001, 1002, 1003 }, ranks.Where(x => x.Statistics.Count == 3).Select(Repository).Order());
        var second = ranks.Where(x => x.Statistics.Count == 2).ToArray();
        Assert.Equal(new ulong[] { 1001, 1003 }, second.Select(Repository).Order()); Assert.All(second, x => Assert.Equal([1001ul, 1003], x.Statistics.Select(p => p.Modules)));
        var cut = Cut([1001, 1003]); var searches = Sent(x => x.Requests, f).ToArray();
        Assert.Equal(new ulong[] { 1001, 1003 }, searches.Select(Repository).Order()); Assert.All(searches, x => Assert.Equal(Ranking(cut, [Repository(x)]), Supplied(x)));
        Assert.Equal(cut.Take(20), page.Results.Select(x => (x.File.Position.RepositoryId, x.File.File.Path[..3])));
        AssertLost(page, plan, [1002], SearchCallFailure.Rejected);
        Assert.Equal([(ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.Ok), (ModuleRankingRound.Rank, 1, SearchAttemptOutcome.Rejected)],
            Rounds(Diagnosed(execution, plan, 1002)));
        Assert.All(new ulong[] { 1001, 1003 }, repository => Assert.Equal([(ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.Ok),
            (ModuleRankingRound.Rank, 1, SearchAttemptOutcome.Ok), (ModuleRankingRound.Rank, 2, SearchAttemptOutcome.Ok)], Rounds(Diagnosed(execution, plan, repository))));
    }

    // When no group stays in the corpus nothing is searched, and the page reports every group unavailable as a search whose every group
    // failed does.
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task Every_group_lost_in_a_round_leaves_nothing_to_search(bool statisticsRound)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        foreach (var state in new[] { f.First, f.Second })
        {
            if (statisticsRound) state.OnStatistics = (_, _) => throw EngineFailure();
            else state.OnRank = (_, _) => throw EngineFailure();
        }
        var (execution, page, plan) = await RunAsync(f, 3);
        using var _ = execution;
        Assert.Equal(statisticsRound ? 0 : 3, Sent(x => x.RankRequests, f).Count()); Assert.Empty(Sent(x => x.Requests, f));
        Assert.Empty(page.Results); Assert.Null(page.Next);
        AssertLost(page, plan, [1001, 1002, 1003], SearchCallFailure.EngineFailure);
        Assert.Equal(GatewayRankingRoundsOutcome.FewerThanTwoGroups, execution.RankingRoundsOutcome);
    }

    // A rank request a node rejects as invalid (INVALID_ARGUMENT) means the nodes do not agree on the ranking inputs: the rank round ends
    // after the first pass, with no cut, and both groups search once without a supplied ranking, each with its own scope, the group whose
    // request was rejected included. No group is unavailable; the rejected group's rank attempt is rejected, without a failover, and it
    // then has a search attempt.
    [Fact]
    public async Task A_rank_request_a_node_rejects_ends_the_rank_round_and_every_group_searches_without_a_ranking()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        foreach (var state in new[] { f.First, f.Second })
        {
            var rank = state.OnRank!;
            state.OnRank = (request, context) => Repository(request) == 1002 ? throw RankRejection() : rank(request, context);
        }
        var (execution, page, plan) = await RunAsync(f, 2);
        using var _ = execution;

        Assert.Equal(GatewayRankingRoundsOutcome.RankRejected, execution.RankingRoundsOutcome);
        var ranks = Sent(x => x.RankRequests, f).ToArray();
        Assert.Equal(new ulong[] { 1001, 1002 }, ranks.Select(Repository).Order()); Assert.All(ranks, x => Assert.Equal(2, x.Statistics.Count));
        var searches = Sent(x => x.Requests, f).ToArray();
        Assert.Equal(new ulong[] { 1001, 1002 }, searches.Select(Repository).Order());
        Assert.All(searches, x => { Assert.Null(x.ModuleRanking); Assert.Equal([Repository(x)], x.Scope.RepositoryIds); });
        AssertLost(page, plan, [], SearchCallFailure.None);
        Assert.Equal(2, execution.RepositoriesSearched());
        (ModuleRankingRound, int, SearchAttemptOutcome) statistics = (ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.Ok);
        Assert.Equal([statistics, (ModuleRankingRound.Rank, 1, SearchAttemptOutcome.Ok)], Rounds(Diagnosed(execution, plan, 1001)));
        var rejected = Diagnosed(execution, plan, 1002);
        Assert.Equal([statistics, (ModuleRankingRound.Rank, 1, SearchAttemptOutcome.Rejected)], Rounds(rejected));
        Assert.Equal(SearchAttemptOutcome.Ok, Assert.Single(rejected.Attempts).Outcome);
        Assert.All(execution.Groups, x => Assert.Equal(SearchAttemptOutcome.Ok, Assert.Single(x.Attempts).Outcome));
    }

    // A rank round ends at the batch with a rejected rank request: here 1002's, of the first batch of two over five groups. The groups of
    // the later batches get no rank call, and all five groups, 1001 that answered in the same batch included, search without a supplied
    // ranking.
    [Fact]
    public async Task A_rank_request_rejected_in_the_first_batch_ends_the_rank_round_before_the_later_batches()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        foreach (var state in new[] { f.First, f.Second })
        {
            var rank = state.OnRank!;
            state.OnRank = (request, context) => Repository(request) == 1002 ? throw RankRejection() : rank(request, context);
        }
        var (execution, page, plan) = await RunAsync(f, 5, new() { ConcurrentGroups = 2 });
        using var _ = execution;

        Assert.Equal(GatewayRankingRoundsOutcome.RankRejected, execution.RankingRoundsOutcome);
        Assert.Equal([(1001ul, 5), (1002ul, 5)], Sent(x => x.RankRequests, f).Select(x => (Repository(x), x.Statistics.Count)).Order());
        var searches = Sent(x => x.Requests, f).ToArray();
        Assert.Equal(new ulong[] { 1001, 1002, 1003, 1004, 1005 }, searches.Select(Repository).Order());
        Assert.All(searches, x => { Assert.Null(x.ModuleRanking); Assert.Equal([Repository(x)], x.Scope.RepositoryIds); });
        AssertLost(page, plan, [], SearchCallFailure.None);
        (ModuleRankingRound, int, SearchAttemptOutcome) statistics = (ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.Ok);
        Assert.Equal([statistics, (ModuleRankingRound.Rank, 1, SearchAttemptOutcome.Ok)], Rounds(Diagnosed(execution, plan, 1001)));
        Assert.Equal([statistics, (ModuleRankingRound.Rank, 1, SearchAttemptOutcome.Rejected)], Rounds(Diagnosed(execution, plan, 1002)));
        Assert.All(new ulong[] { 1003, 1004, 1005 }, repository => Assert.Equal([statistics], Rounds(Diagnosed(execution, plan, repository))));
        Assert.All(execution.Groups, x => Assert.Equal(SearchAttemptOutcome.Ok, Assert.Single(x.Attempts).Outcome));
    }

    // Rank requests every node rejects end the rank round after the first batch: in one batch of three every group got a rank call, in
    // batches of two over five only 1001 and 1002 did. Every group searches without a supplied ranking and none is unavailable.
    [Theory]
    [InlineData(3, 16)] [InlineData(5, 2)]
    public async Task Rank_calls_every_node_rejects_end_the_rank_round_after_one_batch_and_every_group_searches_without_a_ranking(int groups,
        int concurrentGroups)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        foreach (var state in new[] { f.First, f.Second }) state.OnRank = (_, _) => throw RankRejection();
        var (execution, page, plan) = await RunAsync(f, groups, new() { ConcurrentGroups = concurrentGroups });
        using var _ = execution;

        Assert.Equal(GatewayRankingRoundsOutcome.RankRejected, execution.RankingRoundsOutcome);
        Assert.Equal(groups, Sent(x => x.StatisticsRequests, f).Count());
        var ranked = Enumerable.Range(1001, Math.Min(groups, concurrentGroups)).Select(x => (ulong)x).ToArray();
        Assert.Equal(ranked.Select(x => (x, groups)), Sent(x => x.RankRequests, f).Select(x => (Repository(x), x.Statistics.Count)).Order());
        var searches = Sent(x => x.Requests, f).ToArray();
        Assert.Equal(Enumerable.Range(1001, groups).Select(x => (ulong)x), searches.Select(Repository).Order());
        Assert.All(searches, x => { Assert.Null(x.ModuleRanking); Assert.Equal([Repository(x)], x.Scope.RepositoryIds); });
        AssertLost(page, plan, [], SearchCallFailure.None);
        Assert.Equal(groups, execution.RepositoriesSearched());
        (ModuleRankingRound, int, SearchAttemptOutcome) statistics = (ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.Ok);
        Assert.All(plan.Work.Select(x => (ulong)x.Group.Builds[0].RepositoryId), repository => Assert.Equal(ranked.Contains(repository)
            ? [statistics, (ModuleRankingRound.Rank, 1, SearchAttemptOutcome.Rejected)] : [statistics], Rounds(Diagnosed(execution, plan, repository))));
        Assert.All(execution.Groups, x => Assert.Equal(SearchAttemptOutcome.Ok, Assert.Single(x.Attempts).Outcome));
    }

    // The rejection decides only what the remaining corpus does: a group of the same batch without a rank answer for another reason,
    // here one whose rank call failed over and was lost on both replicas, leaves and is reported unavailable, and the rejected group
    // searches without a supplied ranking. The two groups are the fixture's served repositories, so that the failover confirms the read.
    [Fact]
    public async Task A_group_lost_beside_a_rejected_rank_request_is_unavailable_and_the_rejected_group_searches_without_a_ranking()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        var (read, lost) = await TwoServedRepositoriesAsync(f);
        var rejected = read.Repositories.Select(x => (ulong)x.RepositoryId).Single(x => x != lost);
        foreach (var state in new[] { f.First, f.Second })
            state.OnRank = (request, _) => throw (Repository(request) == lost ? TransportFailure() : RankRejection());
        using var budget = Budget(); using var admission = await Admission(f, budget);
        var plan = Plan(read, f.Selector, budget, Strategy()).WithDiagnostics();
        using var execution = await ExecuteAsync(f, plan, read, budget, admission);
        var page = execution.Finish(read);

        Assert.Equal(GatewayRankingRoundsOutcome.RankRejected, execution.RankingRoundsOutcome);
        var ranks = Sent(x => x.RankRequests, f).ToArray();
        Assert.All(ranks, x => Assert.Equal(2, x.Statistics.Count));
        Assert.Equal(new[] { lost, lost, rejected }.Order(), ranks.Select(Repository).Order());
        var search = Assert.Single(Sent(x => x.Requests, f));
        Assert.Equal(rejected, Repository(search)); Assert.Null(search.ModuleRanking); Assert.Equal([rejected], search.Scope.RepositoryIds);
        AssertLost(page, plan, [lost], SearchCallFailure.Unavailable);
        var group = Diagnosed(execution, plan, lost);
        Assert.Equal([(ModuleRankingRound.Rank, SearchAttemptOutcome.Unavailable), (ModuleRankingRound.Rank, SearchAttemptOutcome.Unavailable)],
            group.Rounds!.Where(x => x.Round == ModuleRankingRound.Rank).SelectMany(x => x.Attempts.Select(a => (x.Round, a.Outcome))));
        Assert.Empty(group.Attempts);
        var searched = Diagnosed(execution, plan, rejected);
        Assert.Equal([(ModuleRankingRound.Statistics, 1, SearchAttemptOutcome.Ok), (ModuleRankingRound.Rank, 1, SearchAttemptOutcome.Rejected)], Rounds(searched));
        Assert.Equal(SearchAttemptOutcome.Ok, Assert.Single(searched.Attempts).Outcome);
    }

    // A group that fails only its search is a coverage gap: the ranking stays as computed over every group, so the others' ranks keep the
    // gaps of its modules.
    [Fact]
    public async Task A_group_lost_in_the_search_round_is_a_coverage_gap_with_the_ranking_unchanged()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        foreach (var state in new[] { f.First, f.Second })
        {
            var search = state.OnCall!;
            state.OnCall = (request, context) => Repository(request) == 1002 ? throw EngineFailure() : search(request, context);
        }
        var (execution, page, plan) = await RunAsync(f, 3);
        using var _ = execution;
        Assert.Equal(3, Sent(x => x.RankRequests, f).Count());
        var cut = Cut([1001, 1002, 1003]);
        Assert.All(Sent(x => x.Requests, f), x => Assert.Equal(Ranking(cut, [Repository(x)]), Supplied(x)));
        Assert.Equal(cut.Where(x => x.Repository != 1002).Take(20), page.Results.Select(x => (x.File.Position.RepositoryId, x.File.File.Path[..3])));
        AssertLost(page, plan, [1002], SearchCallFailure.EngineFailure);
    }

    // A node that ignores a supplied ranking, as one of the previous release does, returns a page ranked by its own: a page that does not
    // state the supplied ranking stays out of the merge, without a failover, and its group is a coverage gap with the call rejected. The
    // other groups keep the ranking of the cut.
    [Theory]
    [InlineData(ModuleRankingSource.Unspecified)] [InlineData(ModuleRankingSource.Node)]
    public async Task A_page_that_does_not_state_the_supplied_ranking_is_rejected(ModuleRankingSource source)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        foreach (var state in new[] { f.First, f.Second })
        {
            var search = state.OnCall!;
            state.OnCall = async (request, context) =>
            {
                var response = await search(request, context);
                if (Repository(request) == 1002) response.Page.ModuleRanking = source;
                return response;
            };
        }
        var (execution, page, plan) = await RunAsync(f, 3);
        using var _ = execution;
        Assert.Single(Sent(x => x.Requests, f), x => Repository(x) == 1002);
        var cut = Cut([1001, 1002, 1003]);
        Assert.Equal(cut.Where(x => x.Repository != 1002).Take(20), page.Results.Select(x => (x.File.Position.RepositoryId, x.File.File.Path[..3])));
        AssertLost(page, plan, [1002], SearchCallFailure.Rejected);
        Assert.Equal([SearchAttemptOutcome.Ok, SearchAttemptOutcome.Ok, SearchAttemptOutcome.Rejected],
            execution.Groups.Select(x => Assert.Single(x.Attempts).Outcome).Order());
        Assert.Equal(2, execution.RepositoriesSearched());
    }

    // A query the engine does not run ends the operation in any round as in the search round: no later round starts, the round's work is
    // returned and every replica is released. The caller's outcome of the rounds is Unfinished when the operation ends in a ranking
    // round and Ranked when it ends in the search round.
    [Theory]
    [InlineData("statistics", 1000ul, GatewayRankingRoundsOutcome.Unfinished)] [InlineData("rank", 980ul, GatewayRankingRoundsOutcome.Unfinished)]
    [InlineData("search", 960ul, GatewayRankingRoundsOutcome.Ranked)]
    public async Task A_query_the_engine_does_not_run_ends_the_operation_in_any_round(string round, ulong remaining, GatewayRankingRoundsOutcome rounds)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        var invalid = new InvalidQuery { Reason = QueryError.TooDeep };
        foreach (var state in new[] { f.First, f.Second })
        {
            if (round == "statistics") state.OnStatistics = (_, _) => Task.FromResult(new ModuleStatisticsResponse { InvalidQuery = invalid });
            if (round == "rank") state.OnRank = (_, _) => Task.FromResult(new RankModulesResponse { InvalidQuery = invalid });
            if (round == "search") state.OnCall = (_, _) => Task.FromResult(new SearchResponse { InvalidQuery = invalid });
        }
        using var budget = Budget(); using var admission = await Admission(f, budget);
        var snapshot = Synthetic(await f.PrepareAsync(), 2);
        var outcome = new StrongBox<GatewayRankingRoundsOutcome>();
        var error = await Assert.ThrowsAsync<OperationFailure>(() => new SearchExecutor(f.Call, new()).ExecuteAsync(
            Plan(snapshot, f.Selector, budget, Strategy()), snapshot, 2 * 1024 * 1024, budget, admission, rankingRounds: outcome));
        Assert.Equal((FailureCode.InvalidArgument, CodeQueryParser.NotRun(QueryError.TooDeep).Message), (error.Code, error.Message));
        Assert.Equal(rounds, outcome.Value);
        Assert.Equal(round == "statistics" ? 0 : 2, Sent(x => x.RankRequests, f).Count()); Assert.Equal(round == "search" ? 2 : 0, Sent(x => x.Requests, f).Count());
        Assert.Equal(remaining, budget.RemainingWorkUnits);
        Assert.All(snapshot.Repositories[0].Replicas, x => Assert.Equal(0, f.Selector.Load(x.Node)));
    }

    // A RankModules request over the engine message limit fails the operation as resource exhausted before the pass dispatches any call:
    // here three parts of 1.5 MB each, each valid on its own, which every group's request carries. No group leaves the corpus to make
    // the others fit, none is searched, and only the statistics round spent work.
    [Fact]
    public async Task An_oversized_rank_request_fails_the_operation_before_any_call()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        foreach (var state in new[] { f.First, f.Second })
            state.OnStatistics = (_, _) => Task.FromResult(new ModuleStatisticsResponse { Statistics = new() { Statistics = new()
                { Revision = 1, TermsDigest = Google.Protobuf.ByteString.CopyFrom(new byte[32]), Modules = ulong.MaxValue,
                    FieldTokens = { ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue }, DocumentFrequencies = { Enumerable.Repeat(ulong.MaxValue, 150_000) } },
                Execution = new() { WorkUnits = 10 } } });
        using var budget = Budget(); using var admission = await Admission(f, budget);
        var snapshot = Synthetic(await f.PrepareAsync(), 3);
        var error = await Assert.ThrowsAsync<OperationFailure>(() => ExecuteAsync(f, Plan(snapshot, f.Selector, budget, Strategy()), snapshot, budget, admission));
        Assert.Equal(FailureCode.ResourceExhausted, error.Code);
        Assert.Equal(3, Sent(x => x.StatisticsRequests, f).Count()); Assert.Empty(Sent(x => x.RankRequests, f)); Assert.Empty(Sent(x => x.Requests, f));
        Assert.Equal(970ul, budget.RemainingWorkUnits);
        Assert.All(snapshot.Repositories[0].Replicas, x => Assert.Equal(0, f.Selector.Load(x.Node)));
    }

    // A Search request with a supplied ranking over the engine message limit fails the operation as resource exhausted before the first
    // wave dispatches any call: here the best module of the cut has a directory that leaves its group's request no room. No group is
    // searched, and only the statistics and rank rounds spent work.
    [Fact]
    public async Task An_oversized_ranked_search_request_fails_the_operation_before_any_call()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        var directory = new string('d', CodeReadLimits.MaximumEngineMessageBytes - 64);
        foreach (var state in new[] { f.First, f.Second })
        {
            var rank = state.OnRank!;
            state.OnRank = (request, context) => Repository(request) == 1002 ? Task.FromResult(new RankModulesResponse { Candidates = new()
                { Modules = { new RankedModule { Order = EngineOrderKeys.Modules(20_000, 1002, directory) } }, Execution = new() { WorkUnits = 10 } } })
                : rank(request, context);
        }
        using var budget = Budget(); using var admission = await Admission(f, budget);
        var snapshot = Synthetic(await f.PrepareAsync(), 3);
        var error = await Assert.ThrowsAsync<OperationFailure>(() => ExecuteAsync(f, Plan(snapshot, f.Selector, budget, Strategy()), snapshot, budget, admission));
        Assert.Equal(FailureCode.ResourceExhausted, error.Code);
        Assert.Equal(3, Sent(x => x.RankRequests, f).Count()); Assert.Empty(Sent(x => x.Requests, f));
        Assert.Equal(940ul, budget.RemainingWorkUnits);
        Assert.All(snapshot.Repositories[0].Replicas, x => Assert.Equal(0, f.Selector.Load(x.Node)));
    }

    // Publishes a second repository on both nodes; returns the read of both and the fixture's first repository.
    internal static async Task<(PreparedCodeRead Read, ulong First)> TwoServedRepositoriesAsync(CallFixture f)
    {
        await f.PublishOtherRepositoryAsync();
        await Corfedo.Testing.Processes.Eventual.UntilAsync(async () => (await f.Serving.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead())).Repositories
            is { Count: 2 } routes && routes.All(x => x.Replicas.Count == 2), "both repositories on both nodes");
        return (await f.Serving.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead()), (ulong)f.Serving.RepositoryId);
    }

    // Two leases held on call-b, so every primary goes to call-a and a failover to call-b.
    internal static IDisposable PreferFirst(CallFixture f, PreparedCodeRead read)
    {
        var second = read.Repositories[0].Replicas.Single(x => x.Node.NodeId == "call-b").Node;
        var leases = new[] { f.Selector.Acquire([second])!, f.Selector.Acquire([second])! };
        return new Leases(leases);
    }

    private static async Task<(SearchExecution Execution, MergedSearch Page, SearchExecutionPlan Plan)> RunAsync(CallFixture f, int groups,
        ReadExecutionOptions? limits = null)
    {
        using var budget = Budget(); using var admission = await Admission(f, budget);
        var snapshot = Synthetic(await f.PrepareAsync(), groups);
        var plan = Plan(snapshot, f.Selector, budget, Strategy()).WithDiagnostics();
        var execution = await ExecuteAsync(f, plan, snapshot, budget, admission, limits);
        return (execution, execution.Finish(snapshot), plan);
    }

    private static void AssertLost(MergedSearch page, SearchExecutionPlan plan, ulong[] lost, SearchCallFailure failure)
    {
        foreach (var work in plan.Work)
        {
            var progress = page.Progress.Single(x => x.GroupId == work.Group.Id);
            if (lost.Contains((ulong)work.Group.Builds[0].RepositoryId)) Assert.Equal((SearchGroupState.Unavailable, failure), (progress.State, progress.Failure));
            else Assert.NotEqual(SearchGroupState.Unavailable, progress.State);
        }
    }

    private static RpcException TransportFailure() => new(new(StatusCode.Unavailable, "Controlled transport loss."));
    private static RpcException EngineFailure() => new(new(StatusCode.Internal, "Controlled engine failure."));
    private static RpcException RankRejection() => new(new(StatusCode.InvalidArgument, "Controlled rank request rejection."));

    private sealed class Leases(IReadOnlyList<IDisposable> leases) : IDisposable
    {
        public void Dispose() { foreach (var lease in leases) lease.Dispose(); }
    }
}
