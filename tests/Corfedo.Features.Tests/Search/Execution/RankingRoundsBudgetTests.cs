using System.Runtime.CompilerServices;
using Corfedo.Contracts.Execution;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.History;
using Corfedo.Features.Search.Reads;
using Grpc.Core;
using Microsoft.Extensions.Time.Testing;
using static Corfedo.Features.Tests.Search.Execution.RankingRoundsWorld;
using static Corfedo.Testing.Hosting.Search.SearchWorld;

namespace Corfedo.Features.Tests.Search.Execution;

[Trait("Category", "Integration")]
public sealed class RankingRoundsBudgetTests
{
    // A round's primaries take half the share a search call would, so the other half funds a failover: a dispatched primary that fails
    // keeps its debit and its failover still gets as much work. Complete answers return what they did not spend, and each round shares
    // what the one before left; the search round shares it among its calls as the search wave does.
    [Fact]
    public async Task A_round_reserves_work_for_one_failover_per_group()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        var (read, failing) = await RankingRoundsFailureTests.TwoServedRepositoriesAsync(f);
        var statistics = f.First.OnStatistics!;
        f.First.OnStatistics = (request, context) => Repository(request) == failing ? throw new RpcException(new(StatusCode.Unavailable, "Controlled transport loss.")) : statistics(request, context);
        using var budget = Budget(); using var admission = await Admission(f, budget);
        using var preferFirst = RankingRoundsFailureTests.PreferFirst(f, read);
        using var execution = await ExecuteAsync(f, Plan(read, f.Selector, budget, Strategy()), read, budget, admission);
        execution.Finish(read);

        Assert.Equal([250ul, 250], f.First.StatisticsRequests.Select(x => x.Budget.MaxWorkUnits));
        Assert.Equal(250ul, Assert.Single(f.Second.StatisticsRequests).Budget.MaxWorkUnits);
        // 1000 - 250 kept by the failed primary - 10 - 10 spent: 730, a quarter for each rank primary.
        Assert.All(Sent(x => x.RankRequests, f), x => Assert.Equal(182ul, x.Budget.MaxWorkUnits));
        // 730 - 20: 710, half for each search.
        Assert.All(Sent(x => x.Requests, f), x => Assert.Equal(355ul, x.Budget.MaxWorkUnits));
        Assert.Equal(690ul, budget.RemainingWorkUnits);
    }

    // The page's work total is the work of its groups' searches and of every validated answer of the module ranking rounds. Each call
    // here spends its own power of two, so a missing term shows: per repository 1001, 1002, 1003 the statistics spend 1, 2, 4, the rank
    // calls 8, 16, 32 in a pass over three groups and 64, 128, 256 over two, and the searches 512, 1024, 2048. Over two groups the total
    // is 1 + 2 + 64 + 128 + 512 + 1024. With a pass discarded because 1002 fails its rank call, it includes the answered rank calls of that
    // pass and the statistics of the group the pass lost: 1 + 2 + 4 + 8 + 32 + 64 + 256 + 512 + 2048. A query without module text runs no
    // rounds and reports its searches' work: 512 + 1024.
    [Theory]
    [InlineData("ranked", 2, 1731ul)] [InlineData("discarded", 3, 2927ul)] [InlineData("no-rounds", 2, 1536ul)]
    public async Task The_page_work_total_includes_the_work_of_the_rounds(string shape, int groups, ulong total)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        static ulong Spent(ulong first, ulong repository) => first << (int)(repository - 1001);
        foreach (var state in new[] { f.First, f.Second })
        {
            var statistics = state.OnStatistics!; var rank = state.OnRank!; var search = state.OnCall!;
            state.OnStatistics = async (request, context) =>
            {
                var response = await statistics(request, context);
                response.Statistics.Execution.WorkUnits = Spent(1, Repository(request));
                return response;
            };
            state.OnRank = async (request, context) =>
            {
                if (shape == "discarded" && Repository(request) == 1002) throw new RpcException(new(StatusCode.Internal, "Controlled engine failure."));
                var response = await rank(request, context);
                response.Candidates.Execution.WorkUnits = Spent(request.Statistics.Count == 3 ? 8ul : 64ul, Repository(request));
                return response;
            };
            state.OnCall = async (request, context) =>
            {
                var response = await search(request, context);
                response.Page.Execution.WorkUnits = Spent(512, Repository(request));
                return response;
            };
        }
        using var budget = Budget(100_000); using var admission = await Admission(f, budget);
        var snapshot = Synthetic(await f.PrepareAsync(), groups);
        var strategy = shape == "no-rounds" ? new TreeSearch(new() { Literal = new() { Text = "needle" } }, Strategy().Options) : Strategy();
        var plan = Plan(snapshot, f.Selector, budget, strategy);
        Assert.Equal(shape != "no-rounds", plan.RunsRankingRounds);
        using var execution = await ExecuteAsync(f, plan, snapshot, budget, admission);
        var page = execution.Finish(snapshot);

        Assert.Equal(shape == "no-rounds" ? 0 : groups, Sent(x => x.StatisticsRequests, f).Count());
        Assert.Equal(shape switch { "ranked" => 2, "discarded" => 5, _ => 0 }, Sent(x => x.RankRequests, f).Count());
        Assert.Equal(total, page.Execution!.WorkUnits);
        Assert.Equal(0ul, page.Execution.ArtifactsExamined); Assert.Empty(page.Execution.PartialReasons);
    }

    // Work that cannot fund a round's calls ends the search as a search without progress does: a round whose share is zero sends nothing
    // and its groups leave the corpus with the resource limit, and a step stopped by its work answers without progress and its group
    // leaves the corpus with its reasons, keeping its whole debit. In the search round the group is a coverage gap. A round that loses
    // both groups, a statistics round that sends nothing included, leaves fewer than two in the corpus.
    [Theory]
    [InlineData("statistics-share", 3ul, 0, 0, 0, GatewayRankingRoundsOutcome.FewerThanTwoGroups)] [InlineData("rank-share", 4ul, 2, 0, 0, GatewayRankingRoundsOutcome.FewerThanTwoGroups)]
    [InlineData("statistics-stop", 1000ul, 2, 0, 0, GatewayRankingRoundsOutcome.FewerThanTwoGroups)]
    [InlineData("rank-stop", 1000ul, 2, 2, 0, GatewayRankingRoundsOutcome.FewerThanTwoGroups)] [InlineData("search-stop", 1000ul, 2, 2, 2, GatewayRankingRoundsOutcome.Ranked)]
    public async Task Work_exhaustion_in_a_round_leaves_its_groups_unsearched(string shape, ulong work, int statisticsCalls, int rankCalls, int searchCalls,
        GatewayRankingRoundsOutcome rounds)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        var stop = new NoSearchProgress { Reason = PartialReason.WorkLimit, Execution = new() { WorkUnits = 5, PartialReasons = { PartialReason.WorkLimit } } };
        foreach (var state in new[] { f.First, f.Second })
        {
            if (shape == "statistics-stop") state.OnStatistics = (_, _) => Task.FromResult(new ModuleStatisticsResponse { NoProgress = stop });
            if (shape == "rank-stop") state.OnRank = (_, _) => Task.FromResult(new RankModulesResponse { NoProgress = stop });
            if (shape == "search-stop") state.OnCall = (_, _) => Task.FromResult(new SearchResponse { NoProgress = stop });
        }
        using var budget = Budget(work); using var admission = await Admission(f, budget);
        var snapshot = Synthetic(await f.PrepareAsync(), 2);
        using var execution = await ExecuteAsync(f, Plan(snapshot, f.Selector, budget, Strategy()), snapshot, budget, admission);
        var page = execution.Finish(snapshot);

        Assert.Equal((statisticsCalls, rankCalls, searchCalls),
            (Sent(x => x.StatisticsRequests, f).Count(), Sent(x => x.RankRequests, f).Count(), Sent(x => x.Requests, f).Count()));
        Assert.Equal(rounds, execution.RankingRoundsOutcome);
        Assert.Empty(page.Results);
        Assert.All(page.Progress, x => Assert.Equal((SearchGroupState.Unavailable, SearchCallFailure.ResourceLimit), (x.State, x.Failure)));
        Assert.All(page.Progress, x => Assert.Equal(shape.EndsWith("-stop", StringComparison.Ordinal) ? new[] { PartialReason.WorkLimit } : [], x.PartialReasons));
        // A share of zero spends nothing; a stopped step keeps the share it was given: 250 per statistics primary, 245 per rank primary
        // after the statistics spent 20, and 480 per search after the rank spent 20 more.
        Assert.Equal(shape switch { "statistics-share" => 3ul, "rank-share" => 2ul, "statistics-stop" => 500ul, "rank-stop" => 490ul, _ => 0ul },
            budget.RemainingWorkUnits);
    }

    // A read whose remaining deadline cannot fund a round's step sends none of its calls and its groups leave the corpus, or are a coverage
    // gap in the search round, with the deadline as their failure. A read deadline that passes during a round ends the operation as it
    // does in the search round, before any later round.
    [Theory]
    [InlineData("statistics")] [InlineData("rank")] [InlineData("search")] [InlineData("expired")]
    public async Task Deadline_exhaustion_in_a_round_ends_the_search(string shape)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        var clock = new FakeTimeProvider(); using var budget = Budget(clock: clock); using var admission = await Admission(f, budget);
        var left = shape == "expired" ? TimeSpan.Zero : TimeSpan.FromMilliseconds(1);
        // Once both groups' calls of the round before are running, the clock leaves only `left` of the read.
        var arrived = 0; var advanced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Spend()
        {
            if (Interlocked.Increment(ref arrived) == 2) { clock.Advance(budget.Remaining - left); advanced.TrySetResult(); }
            await advanced.Task;
        }
        foreach (var state in new[] { f.First, f.Second })
        {
            var statistics = state.OnStatistics!; var rank = state.OnRank!;
            if (shape is "rank" or "expired") state.OnStatistics = async (request, context) => { await Spend(); return await statistics(request, context); };
            if (shape == "search") state.OnRank = async (request, context) => { await Spend(); return await rank(request, context); };
        }
        var snapshot = Synthetic(await f.PrepareAsync(), 2);
        var plan = Plan(snapshot, f.Selector, budget, Strategy());
        if (shape == "statistics") clock.Advance(budget.Remaining - left);
        if (shape == "expired")
        {
            var error = await Assert.ThrowsAsync<OperationFailure>(() => ExecuteAsync(f, plan, snapshot, budget, admission));
            Assert.Equal(FailureCode.DeadlineExceeded, error.Code);
            Assert.Equal(2, Sent(x => x.StatisticsRequests, f).Count()); Assert.Empty(Sent(x => x.RankRequests, f)); Assert.Empty(Sent(x => x.Requests, f));
            return;
        }
        using var execution = await ExecuteAsync(f, plan, snapshot, budget, admission);
        var page = execution.Finish(snapshot);
        Assert.Equal((shape == "statistics" ? 0 : 2, shape == "search" ? 2 : 0, 0),
            (Sent(x => x.StatisticsRequests, f).Count(), Sent(x => x.RankRequests, f).Count(), Sent(x => x.Requests, f).Count()));
        Assert.Empty(page.Results);
        Assert.All(page.Progress, x => Assert.Equal((SearchGroupState.Unavailable, SearchCallFailure.Deadline), (x.State, x.Failure)));
        Assert.All(snapshot.Repositories[0].Replicas, x => Assert.Equal(0, f.Selector.Load(x.Node)));
    }

    // A search whose plan runs the rounds and whose budget is cancelled or expired before the execution begins ends at the executor's
    // first check, before any round: the caller's outcome of the rounds is Unfinished and no call is sent.
    [Theory]
    [InlineData("cancelled")] [InlineData("expired")]
    public async Task A_search_that_ends_before_the_first_round_reports_its_rounds_unfinished(string shape)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var clock = new FakeTimeProvider();
        using var budget = new ReadBudget(new() { Deadline = TimeSpan.FromSeconds(10), MaximumWorkUnits = 1000 }, null, null, caller.Token, clock);
        using var admission = await Admission(f, budget);
        var snapshot = Synthetic(await f.PrepareAsync(), 2);
        var plan = Plan(snapshot, f.Selector, budget, Strategy());
        Assert.True(plan.RunsRankingRounds);
        if (shape == "cancelled") await caller.CancelAsync(); else clock.Advance(budget.Remaining);
        var outcome = new StrongBox<GatewayRankingRoundsOutcome>();
        var error = await Assert.ThrowsAnyAsync<Exception>(() => new SearchExecutor(f.Call, new()).ExecuteAsync(plan, snapshot, 2 * 1024 * 1024,
            budget, admission, rankingRounds: outcome));
        if (shape == "cancelled") Assert.IsAssignableFrom<OperationCanceledException>(error);
        else Assert.Equal(FailureCode.DeadlineExceeded, Assert.IsType<OperationFailure>(error).Code);
        Assert.Equal(GatewayRankingRoundsOutcome.Unfinished, outcome.Value);
        Assert.Empty(Sent(x => x.StatisticsRequests, f)); Assert.Empty(Sent(x => x.RankRequests, f)); Assert.Empty(Sent(x => x.Requests, f));
    }
}
