using static Corfedo.Testing.Application.Search.ExecutionRoutes;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Engine;
using Corfedo.Features.Search.Engine;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.Symbols;
using Google.Protobuf;

namespace Corfedo.Features.Tests.Search.Execution;

[Trait("Category", "Unit")]
public sealed class RankingRoundRequestTests
{
    // Only a strategy that ranks modules is in the rounds mode: a usage search over the same replicas, all of which serve the rounds, is
    // not and has no request of the rounds.
    [Fact]
    public void Only_a_strategy_that_ranks_modules_runs_the_rounds()
    {
        var snapshot = Snapshot(Route(1, [Serving("a")]), Route(2, [Serving("b")]));
        using var budget = Budget();
        var tree = SearchExecutionGroups.Create(snapshot, new(), budget, Search);
        Assert.True(tree.RoundsMode); Assert.All(tree.Work, x => Assert.IsAssignableFrom<PreparedRankingRequest>(x.Ranking));
        var usages = SearchExecutionGroups.Create(snapshot, new(), budget, UsageSearch.Create("Needle", null, null,
            new() { ResultType = SearchResultType.FileMatch, PageSize = 20 }, null, []));
        Assert.False(usages.RoundsMode); Assert.All(usages.Work, x => Assert.False(x.RoundsMode));
        Assert.All(usages.Work, x => Assert.Throws<InvalidOperationException>(() => x.Ranking));
    }

    // A plan without a group, as when no repository of the read has a replica, is not in the rounds mode.
    [Fact]
    public void A_plan_without_a_group_is_not_in_the_rounds_mode()
    {
        var snapshot = Snapshot(Route(1, []), Route(2, []));
        using var budget = Budget(); var plan = SearchExecutionGroups.Create(snapshot, new(), budget, Search);
        Assert.Empty(plan.Work); Assert.Equal([1L, 2L], plan.UnavailableRepositories); Assert.False(plan.RoundsMode);
    }

    // In the rounds the statistics, rank and search requests of a group carry the group's repositories as scope, its own pins and the
    // query, shared by the three calls; the parts are forwarded unchanged and the budget is the call's.
    [Fact]
    public void Rounds_requests_of_a_group_share_its_scope_query_and_pins()
    {
        var a = Serving("a"); var snapshot = Snapshot(Route(1, [a]), Route(2, [a]), Route(3, [Serving("b")]), Route(4, []));
        using var budget = Budget(); var plan = SearchExecutionGroups.Create(snapshot, new(), budget, Search);
        Assert.True(plan.RoundsMode); Assert.Equal(2, plan.Groups.Count); Assert.Equal([4L], plan.UnavailableRepositories);
        var parts = new[] { Part(2), Part(0) };
        foreach (var work in plan.Work)
        {
            var limit = new ExecutionBudget { DeadlineMs = 900, MaxWorkUnits = 300 };
            var statistics = work.Ranking.Statistics(limit); var rank = work.Ranking.Rank(limit, PreparedRankingRequest.Measure(parts)); var search = work.Ranking.Search(limit, null, null);
            var repositories = work.Group.Builds.Select(x => (ulong)x.RepositoryId).ToArray();
            Assert.Equal(repositories, statistics.Scope.RepositoryIds); Assert.Equal(EngineGuid.ToBytes(snapshot.Authority.TenantId), statistics.Scope.TenantId);
            Assert.Equal(repositories, statistics.Builds.RepositoryIds); Assert.Equal(work.Group.Pins(), statistics.Builds);
            Assert.Same(statistics.Scope, rank.Scope); Assert.Same(statistics.Scope, search.Scope);
            Assert.Same(statistics.Builds, rank.Builds); Assert.Same(statistics.Builds, search.Builds);
            Assert.Same(statistics.Query, rank.Query); Assert.Same(statistics.Query, search.Query); Assert.Equal(Search.Request(work.Group, snapshot, new(), null, roundsMode: false).Query, statistics.Query);
            Assert.Equal(limit, statistics.Budget); Assert.NotSame(limit, statistics.Budget); Assert.Equal(limit, rank.Budget); Assert.Equal(limit, search.Budget);
            Assert.Equal(parts.Length, rank.Statistics.Count); Assert.All(parts.Zip(rank.Statistics), x => Assert.Same(x.First, x.Second));
        }
        Assert.Equal(Search.Request(plan.Groups[1], snapshot, new(), null, roundsMode: true).Scope, plan.Work[1].Ranking.Search(new(), null, null).Scope);
    }

    // A request outside the rounds mode keeps the read's whole scope, unavailable repositories included, so nodes without the rounds rank
    // modules alike; its prepared request is not one of the rounds.
    [Fact]
    public void One_wave_requests_keep_the_whole_read_scope()
    {
        var snapshot = Snapshot(Route(1, [Serving("a")]), Route(2, [Node("old")]), Route(3, []));
        using var budget = Budget(); var plan = SearchExecutionGroups.Create(snapshot, new(), budget, Search);
        Assert.False(plan.RoundsMode); Assert.Equal(2, plan.Groups.Count);
        foreach (var work in plan.Work)
        {
            Assert.IsNotAssignableFrom<PreparedRankingRequest>(work.Request);
            var request = Search.Request(work.Group, snapshot, new(), null, roundsMode: false);
            Assert.Equal(new ulong[] { 1, 2, 3 }, request.Scope.RepositoryIds);
            Assert.Equal(work.Group.Builds.Select(x => (ulong)x.RepositoryId), request.Builds.RepositoryIds);
            Assert.Throws<InvalidOperationException>(() => work.Ranking);
        }
    }

    // A search without a ranking has none on the wire, so the node ranks the pinned builds; a supplied ranking is sent as given, an
    // empty one included; the position and budget are the call's.
    [Fact]
    public void Search_ranking_is_absent_empty_or_supplied()
    {
        var snapshot = Snapshot(Route(1, [Serving("a")]), Route(2, [Serving("b")]));
        using var budget = Budget(); var work = SearchExecutionGroups.Create(snapshot, new(), budget, Search).Work[0];
        var repository = (ulong)work.Group.Builds[0].RepositoryId; var position = EngineOrderKeys.File(3, new() { RepositoryId = repository });
        Assert.Null(work.Ranking.Search(new(), position, null).ModuleRanking);
        var empty = work.Ranking.Search(new(), null, new()); Assert.NotNull(empty.ModuleRanking); Assert.Empty(empty.ModuleRanking.Modules);
        var ranking = new ModuleRanking { Modules = { new ModuleRank { RepositoryId = repository, Directory = "src", Rank = 4 } } };
        var supplied = work.Ranking.Search(new() { MaxWorkUnits = 7 }, position, ranking);
        Assert.Equal(ranking, supplied.ModuleRanking); Assert.Equal(position, supplied.After); Assert.Equal(7ul, supplied.Budget.MaxWorkUnits);
        // A send never changes the prepared request.
        Assert.Null(work.Ranking.Search(new(), null, null).ModuleRanking); Assert.True(work.Ranking.Search(new(), null, null).After.IsEmpty);
    }

    // The rank and ranked Search checks count the largest budget a call can send and accept exactly the requests that fit the engine
    // message limit with it: here a part's digest and a module's directory have the longest length that fits and one byte more. A send
    // does not check, so it builds a request over the limit.
    [Fact]
    public void Rank_and_ranked_search_checks_accept_exactly_the_requests_within_the_engine_message_limit()
    {
        var snapshot = Snapshot(Route(1, [Serving("a")]), Route(2, [Serving("b")]));
        using var budget = Budget(); var work = SearchExecutionGroups.Create(snapshot, new(), budget, Search).Work[0];
        var repository = (ulong)work.Group.Builds[0].RepositoryId; var position = EngineOrderKeys.File(3, new() { RepositoryId = repository });
        var largest = new ExecutionBudget { DeadlineMs = uint.MaxValue, MaxWorkUnits = ulong.MaxValue };
        ModuleStatisticsPart[] Parts(int digest) => [Part(1), new() { Revision = 1, TermsDigest = ByteString.CopyFrom(new byte[digest]) }];
        ModuleRanking Ranking(int directory) => new() { Modules = { new ModuleRank { RepositoryId = repository, Directory = new('d', directory), Rank = 0 } } };

        var digest = Largest(length => work.Ranking.Rank(largest, PreparedRankingRequest.Measure(Parts(length))).CalculateSize());
        work.Ranking.CheckRank(PreparedRankingRequest.Measure(Parts(digest)));
        Assert.Equal(FailureCode.ResourceExhausted, Assert.Throws<OperationFailure>(() => work.Ranking.CheckRank(PreparedRankingRequest.Measure(Parts(digest + 1)))).Code);
        Assert.True(work.Ranking.Rank(largest, PreparedRankingRequest.Measure(Parts(digest + 1))).CalculateSize() > CodeReadLimits.MaximumEngineMessageBytes);

        var directory = Largest(length => work.Ranking.Search(largest, position, Ranking(length)).CalculateSize());
        work.Ranking.CheckSearch(position, Ranking(directory));
        Assert.Equal(FailureCode.ResourceExhausted, Assert.Throws<OperationFailure>(() => work.Ranking.CheckSearch(position, Ranking(directory + 1))).Code);
        Assert.True(work.Ranking.Search(largest, position, Ranking(directory + 1)).CalculateSize() > CodeReadLimits.MaximumEngineMessageBytes);
        // Without the position the same ranking fits.
        work.Ranking.CheckSearch(null, Ranking(directory + 1));
    }

    // Planning checks every group's Search request against the engine message limit, in the rounds mode and outside it: a query of the
    // longest text that fits plans, one byte longer fails as resource exhausted.
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public void Planning_checks_the_search_request_against_the_engine_message_limit(bool rounds)
    {
        var snapshot = rounds ? Snapshot(Route(1, [Serving("a")]), Route(2, [Serving("b")])) : Snapshot(Route(1, [Node("a")]), Route(2, [Node("b")]));
        using var budget = Budget(); var plan = SearchExecutionGroups.Create(snapshot, new(), budget, Search);
        Assert.Equal(rounds, plan.RoundsMode); var group = plan.Groups[0];
        SearchAst Query(int length) => new() { Literal = new() { Text = new('x', length) } };
        var text = Largest(length =>
        {
            var request = Search.Request(group, snapshot, new(), null, roundsMode: rounds);
            request.Query = Query(length);
            return request.CalculateSize();
        });
        Assert.Equal(2, SearchExecutionGroups.Create(snapshot, new(), budget, new TreeSearch(Query(text), Search.Options)).Work.Count);
        Assert.Equal(FailureCode.ResourceExhausted, Assert.Throws<OperationFailure>(() =>
            SearchExecutionGroups.Create(snapshot, new(), budget, new TreeSearch(Query(text + 1), Search.Options))).Code);
    }

    // The largest padding with which a request still fits the engine message limit, counted down from one that does not.
    private static int Largest(Func<int, int> size)
    {
        var length = CodeReadLimits.MaximumEngineMessageBytes - size(0) + 8;
        Assert.True(size(length) > CodeReadLimits.MaximumEngineMessageBytes);
        while (size(length) > CodeReadLimits.MaximumEngineMessageBytes) length--;
        return length;
    }

    private static readonly TreeSearch Search = new(new() { Literal = new() { Text = "needle" } }, new() { PageSize = 20, SnippetBytes = 512 });
    private static EngineReadNode Serving(string id) => Node(id) with { ServesRankingRounds = true };
    private static ModuleStatisticsPart Part(int terms) =>
        new() { Revision = 1, Modules = 5, FieldTokens = { 1, 2, 3, 4 }, DocumentFrequencies = { Enumerable.Repeat(1ul, 4 * terms) } };
    private static ReadBudget Budget() => new(new() { Deadline = TimeSpan.FromMinutes(1), MaximumDeadline = TimeSpan.FromMinutes(1) }, null, null, CancellationToken.None);
}
