using static Corfedo.Testing.Hosting.Search.SearchWorld;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Engine;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Reads;
using Grpc.Core;
using Microsoft.Extensions.Time.Testing;

namespace Corfedo.Features.Tests.Search.Execution;

[Trait("Category", "Integration")]
public sealed class RankingRoundCallTests
{
    // The three calls of a group carry its scope, query and pins. Each round returns its validated answer, the statistics part as the
    // node sent it, returns the work it did not spend and ends its replica lease at validation; the search sends the cut's ranking.
    [Fact]
    public async Task Rounds_answer_with_validated_parts_and_candidates_and_settle_at_validation()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); var snapshot = await f.PrepareAsync();
        var repository = (ulong)f.Serving.RepositoryId;
        var part = new ModuleStatisticsPart { Revision = 1, TermsDigest = Google.Protobuf.ByteString.CopyFrom(new byte[32]), Modules = 4,
            FieldTokens = { 9, 8, 7, 6 }, DocumentFrequencies = { 1, 2, 3, 4 }, Names = { new RepositoryNameMatch { RepositoryId = repository, Leaf = true, Covered = 1 } } };
        var keys = new[] { EngineOrderKeys.Modules(8, repository, "src"), EngineOrderKeys.Modules(2, repository, ".") };
        foreach (var state in new[] { f.First, f.Second })
        {
            state.OnStatistics = (_, _) => Task.FromResult(new ModuleStatisticsResponse { Statistics = new() { Statistics = part, Execution = new() { WorkUnits = 10 } } });
            state.OnRank = (_, _) => Task.FromResult(new RankModulesResponse { Candidates = new()
                { Modules = { keys.Select(x => new RankedModule { Order = x }) }, Execution = new() { WorkUnits = 20 } } });
        }
        using var budget = Budget(); using var admission = await Admission(f, budget);
        var plan = SearchExecutionGroups.Create(snapshot, f.Selector, budget, Search()); var work = Assert.Single(plan.Work);
        Assert.True(plan.RoundsMode);

        var statistics = await f.Call.StatisticsAsync(work, snapshot, budget, admission, budget.Allocate(400));
        Assert.Equal(SearchCallFailure.None, statistics.Failure); Assert.Equal(part, statistics.Answer); Assert.Same(work.Group, statistics.Group);
        Assert.Equal(1, ModuleRankingCut.Terms(statistics.Answer!)); Assert.Empty(statistics.Attempts); Assert.Null(statistics.RefreshedAuthority);
        Assert.Equal(990ul, budget.RemainingWorkUnits); AssertSettled(f, snapshot);

        var rank = await f.Call.RankAsync(work, snapshot, budget, admission, budget.Allocate(400),
            PreparedRankingRequest.Measure([statistics.Answer!, statistics.Answer!]), statistics.Node!);
        Assert.Equal(SearchCallFailure.None, rank.Failure); Assert.Equal(keys, rank.Answer!);
        Assert.Equal(970ul, budget.RemainingWorkUnits); AssertSettled(f, snapshot);

        var ranking = Assert.Single(ModuleRankingCut.Cut([rank.Answer!]));
        using (var search = await f.Call.ExecuteAsync(work, snapshot, budget, admission, budget.Allocate(400), searchAfter: null, ranking: ranking))
            Assert.NotNull(search.Page);
        using (var unranked = await f.Call.ExecuteAsync(work, snapshot, budget, admission, budget.Allocate(400), searchAfter: null, ranking: null))
            Assert.NotNull(unranked.Page);

        var sentStatistics = Assert.Single(f.First.StatisticsRequests.Concat(f.Second.StatisticsRequests));
        var sentRank = Assert.Single(f.First.RankRequests.Concat(f.Second.RankRequests));
        var sentSearches = f.First.Requests.Concat(f.Second.Requests).ToArray(); Assert.Equal(2, sentSearches.Length);
        Assert.Equal([repository], sentStatistics.Scope.RepositoryIds); Assert.Equal([repository], sentStatistics.Builds.RepositoryIds);
        Assert.Equal(400ul, sentStatistics.Budget.MaxWorkUnits); Assert.Equal(new[] { part, part }, sentRank.Statistics);
        foreach (var sent in sentSearches)
        {
            Assert.Equal(sentStatistics.Scope, sent.Scope); Assert.Equal(sentStatistics.Builds, sent.Builds); Assert.Equal(sentStatistics.Query, sent.Query);
        }
        Assert.Equal(sentStatistics.Scope, sentRank.Scope); Assert.Equal(sentStatistics.Builds, sentRank.Builds); Assert.Equal(sentStatistics.Query, sentRank.Query);
        Assert.Equal([(repository, "src", 0u), (repository, ".", 1u)], sentSearches.Single(x => x.ModuleRanking is not null).ModuleRanking.Modules
            .Select(x => (x.RepositoryId, x.Directory, x.Rank)));
        Assert.Single(sentSearches, x => x.ModuleRanking is null);
    }

    // A transport failure fails over once to the other replica with the refreshed read; the failed attempt keeps its debit and the
    // answering one returns its unused work. Both attempts are recorded when diagnostics are asked for.
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task A_transport_failure_fails_over_to_another_replica(bool statisticsRound)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); var snapshot = await f.PrepareAsync();
        f.First.OnStatistics = (_, _) => throw TransportFailure(); f.First.OnRank = (_, _) => throw TransportFailure();
        using var preferFirst = f.Selector.Acquire([Replica(snapshot, "call-b")]);
        using var budget = Budget(); using var admission = await Admission(f, budget);
        var work = Assert.Single(SearchExecutionGroups.Create(snapshot, f.Selector, budget, Search()).WithDiagnostics().Work);
        var (failure, answered, attempts, refreshed) = await RoundAsync(f, statisticsRound, work, snapshot, budget, admission, 400);
        Assert.Equal(SearchCallFailure.None, failure); Assert.True(answered); Assert.True(refreshed);
        Assert.Equal(1, Calls(f.First, statisticsRound)); Assert.Equal(1, Calls(f.Second, statisticsRound));
        Assert.Equal(590ul, budget.RemainingWorkUnits);
        Assert.Equal([(SearchAttemptOutcome.Unavailable, "call-a"), (SearchAttemptOutcome.Ok, "call-b")], attempts.Select(x => (x.Outcome, x.NodeId!)));
        Assert.Equal(0, f.Selector.Load(Replica(snapshot, "call-a"))); Assert.Equal(1, f.Selector.Load(Replica(snapshot, "call-b")));
    }

    // A node without the group's builds fails over to a replica that holds them; the node that answered missing builds did no work.
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task Missing_builds_are_answered_by_another_replica(bool statisticsRound)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); var snapshot = await f.PrepareAsync();
        f.First.OnStatistics = (_, _) => Task.FromResult(new ModuleStatisticsResponse { MissingBuilds = new() });
        f.First.OnRank = (_, _) => Task.FromResult(new RankModulesResponse { MissingBuilds = new() });
        using var preferFirst = f.Selector.Acquire([Replica(snapshot, "call-b")]);
        using var budget = Budget(); using var admission = await Admission(f, budget);
        var work = Assert.Single(SearchExecutionGroups.Create(snapshot, f.Selector, budget, Search()).Work);
        var (failure, answered, _, refreshed) = await RoundAsync(f, statisticsRound, work, snapshot, budget, admission, 1000);
        Assert.Equal(SearchCallFailure.None, failure); Assert.True(answered); Assert.True(refreshed);
        Assert.Equal(1, Calls(f.First, statisticsRound)); Assert.Equal(1, Calls(f.Second, statisticsRound));
        Assert.Equal(990ul, budget.RemainingWorkUnits);
    }

    // Admission pressure, a step without progress, a query the engine does not run and an engine refusal never fail over. A call never dispatched returns all its work, a dispatched one that fails keeps it, and an invalid query is reported.
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task Failures_other_than_transport_do_not_fail_over(bool statisticsRound)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); var snapshot = await f.PrepareAsync();
        using var preferFirst = f.Selector.Acquire([Replica(snapshot, "call-b")]);
        var cases = new (string Name, SearchCallFailure Failure, ulong Remaining, int Calls)[]
        {
            ("admission", SearchCallFailure.ResourceLimit, 1000, 0), ("no-progress", SearchCallFailure.Deadline, 600, 1),
            ("invalid-query", SearchCallFailure.Rejected, 1000, 1), ("refused", SearchCallFailure.ResourceLimit, 600, 1)
        };
        foreach (var (name, expected, remaining, calls) in cases)
        {
            var before = Calls(f.First, statisticsRound);
            f.First.OnStatistics = (_, _) => name switch
            {
                "no-progress" => Task.FromResult(new ModuleStatisticsResponse { NoProgress = NoProgress() }),
                "invalid-query" => Task.FromResult(new ModuleStatisticsResponse { InvalidQuery = new() { Reason = QueryError.TooDeep } }),
                _ => throw new RpcException(new(StatusCode.ResourceExhausted, "Controlled ranking lane refusal."))
            };
            f.First.OnRank = (_, _) => name switch
            {
                "no-progress" => Task.FromResult(new RankModulesResponse { NoProgress = NoProgress() }),
                "invalid-query" => Task.FromResult(new RankModulesResponse { InvalidQuery = new() { Reason = QueryError.TooDeep } }),
                _ => throw new RpcException(new(StatusCode.ResourceExhausted, "Controlled ranking lane refusal."))
            };
            using var budget = Budget();
            using var admission = await (name == "admission" ? new ReadAdmission(new() { ActivePerNode = 1, QueuedPerNode = 0 }) : new ReadAdmission(new()))
                .EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
            using var occupied = name == "admission" ? await admission.EnterNodeAsync("call-a") : null;
            var work = Assert.Single(SearchExecutionGroups.Create(snapshot, f.Selector, budget, Search()).Work);
            var result = statisticsRound ? Outcome(await f.Call.StatisticsAsync(work, snapshot, budget, admission, budget.Allocate(400)))
                : Outcome(await f.Call.RankAsync(work, snapshot, budget, admission, budget.Allocate(400), PreparedRankingRequest.Measure([new()]),
                    Replica(snapshot, "call-a")));
            Assert.Equal(expected, result.Failure); Assert.False(result.Answered); Assert.Null(result.RefreshedAuthority);
            Assert.Equal(remaining, budget.RemainingWorkUnits);
            Assert.Equal(calls, Calls(f.First, statisticsRound) - before); Assert.Equal(0, Calls(f.Second, statisticsRound));
            Assert.Equal(name == "invalid-query", result.InvalidQuery is not null);
            Assert.Equal(name == "no-progress" ? [PartialReason.Deadline] : [], result.PartialReasons);
        }
        Assert.Equal(0, f.Selector.Load(Replica(snapshot, "call-a")));
    }

    // Only complete answers count: an answer without an execution summary, with more work than allocated or with a partial reason, a
    // statistics answer without its part or with a part a node would reject (of another shape, or naming a repository the group does
    // not pin) and an invalid candidate list are rejected, keep their debit and do not fail over.
    [Fact]
    public async Task Incomplete_and_invalid_answers_are_rejected()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); var snapshot = await f.PrepareAsync();
        using var preferFirst = f.Selector.Acquire([Replica(snapshot, "call-b")]);
        var repository = (ulong)f.Serving.RepositoryId;
        var digest = Google.Protobuf.ByteString.CopyFrom(new byte[32]);
        var part = new ModuleStatisticsPart { TermsDigest = digest, FieldTokens = { 0, 0, 0, 0 } };
        var statistics = new (string Name, ModuleStatisticsResult Result)[]
        {
            ("no-execution", new() { Statistics = part }), ("over-allocation", new() { Statistics = part, Execution = new() { WorkUnits = 401 } }),
            ("partial", new() { Statistics = part, Execution = new() { WorkUnits = 5, PartialReasons = { PartialReason.WorkLimit } } }),
            ("no-part", new() { Execution = new() { WorkUnits = 5 } }),
            ("malformed-part", new() { Statistics = new() { TermsDigest = digest, FieldTokens = { 0, 0, 0, 0 }, DocumentFrequencies = { Enumerable.Repeat(1ul, 9) } },
                Execution = new() { WorkUnits = 5 } }),
            ("unpinned-name", new() { Statistics = new() { TermsDigest = digest, FieldTokens = { 0, 0, 0, 0 }, DocumentFrequencies = { 0, 0, 0, 0 },
                Names = { new RepositoryNameMatch { RepositoryId = repository + 1, Covered = 1 } } }, Execution = new() { WorkUnits = 5 } })
        };
        var candidates = new (string Name, ModuleCandidates Result)[]
        {
            ("no-execution", new()), ("over-allocation", new() { Execution = new() { WorkUnits = 401 } }),
            ("partial", new() { Execution = new() { WorkUnits = 5, PartialReasons = { PartialReason.Deadline } } }),
            ("descending", new() { Execution = new() { WorkUnits = 5 }, Modules = { new RankedModule { Order = EngineOrderKeys.Modules(1, repository, "a") },
                new RankedModule { Order = EngineOrderKeys.Modules(2, repository, "b") } } }),
            ("outside-pins", new() { Execution = new() { WorkUnits = 5 }, Modules = { new RankedModule { Order = EngineOrderKeys.Modules(1, repository + 1, "a") } } })
        };
        foreach (var (_, answer) in statistics)
        {
            f.First.OnStatistics = (_, _) => Task.FromResult(new ModuleStatisticsResponse { Statistics = answer });
            using var budget = Budget(); using var admission = await Admission(f, budget);
            var work = Assert.Single(SearchExecutionGroups.Create(snapshot, f.Selector, budget, Search()).Work);
            var result = await f.Call.StatisticsAsync(work, snapshot, budget, admission, budget.Allocate(400));
            Assert.Equal(SearchCallFailure.Rejected, result.Failure); Assert.Null(result.Answer); Assert.Equal(600ul, budget.RemainingWorkUnits);
        }
        foreach (var (_, answer) in candidates)
        {
            f.First.OnRank = (_, _) => Task.FromResult(new RankModulesResponse { Candidates = answer });
            using var budget = Budget(); using var admission = await Admission(f, budget);
            var work = Assert.Single(SearchExecutionGroups.Create(snapshot, f.Selector, budget, Search()).Work);
            var result = await f.Call.RankAsync(work, snapshot, budget, admission, budget.Allocate(400), PreparedRankingRequest.Measure([new()]), Replica(snapshot, "call-a"));
            Assert.Equal(SearchCallFailure.Rejected, result.Failure); Assert.Null(result.Answer); Assert.Equal(600ul, budget.RemainingWorkUnits);
            Assert.False(result.RequestRejected);
        }
        Assert.Equal(statistics.Length, f.First.StatisticsRequests.Count); Assert.Equal(candidates.Length, f.First.RankRequests.Count);
        Assert.Empty(f.Second.StatisticsRequests); Assert.Empty(f.Second.RankRequests);
        Assert.Equal(0, f.Selector.Load(Replica(snapshot, "call-a")));
    }

    // A rank request the node rejects as invalid (INVALID_ARGUMENT) fails the call as Rejected, without a failover, and marks the result
    // as the node's rejection of the request. FAILED_PRECONDITION and OUT_OF_RANGE, which no node answers to a rank request, fail the call
    // as Rejected without that mark.
    [Theory]
    [InlineData(StatusCode.InvalidArgument, true)] [InlineData(StatusCode.FailedPrecondition, false)] [InlineData(StatusCode.OutOfRange, false)]
    public async Task Only_a_rank_request_the_node_rejects_as_invalid_is_marked_as_rejected_by_the_node(StatusCode status, bool marked)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); var snapshot = await f.PrepareAsync();
        f.First.OnRank = f.Second.OnRank = (_, _) => throw new RpcException(new(status, "Controlled rank request rejection."));
        using var budget = Budget(); using var admission = await Admission(f, budget);
        var work = Assert.Single(SearchExecutionGroups.Create(snapshot, f.Selector, budget, Search()).WithDiagnostics().Work);
        var result = await f.Call.RankAsync(work, snapshot, budget, admission, budget.Allocate(400), PreparedRankingRequest.Measure([new()]), Replica(snapshot, "call-a"));
        Assert.Equal(SearchCallFailure.Rejected, result.Failure); Assert.Null(result.Answer); Assert.Equal(marked, result.RequestRejected);
        Assert.Equal([(SearchAttemptOutcome.Rejected, "call-a")], result.Attempts.Select(x => (x.Outcome, x.NodeId!)));
        Assert.Single(f.First.RankRequests); Assert.Empty(f.Second.RankRequests);
        Assert.Equal(0, f.Selector.Load(Replica(snapshot, "call-a")));
    }

    // An INVALID_ARGUMENT raised before the rank request is dispatched did not come from a node: the call fails as Rejected without the
    // mark of the node's rejection, no node receives a rank request and the call's work, which it did not spend, returns to the budget.
    [Fact]
    public async Task An_invalid_argument_raised_before_dispatch_is_not_marked_as_rejected_by_the_node()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); var snapshot = await f.PrepareAsync();
        using var budget = Budget(); using var admission = await Admission(f, budget);
        var planned = Assert.Single(SearchExecutionGroups.Create(snapshot, f.Selector, budget, Search()).Work);
        var work = new SearchGroupWork(planned.Group, new RejectedBeforeDispatch(planned.Ranking), true, snapshot, planned.Group.EligibleReplicas(snapshot));
        var result = await f.Call.RankAsync(work, snapshot, budget, admission, budget.Allocate(400), PreparedRankingRequest.Measure([new()]), Replica(snapshot, "call-a"));
        Assert.Equal(SearchCallFailure.Rejected, result.Failure); Assert.Null(result.Answer); Assert.False(result.RequestRejected);
        Assert.Empty(f.First.RankRequests); Assert.Empty(f.Second.RankRequests);
        Assert.Equal(1000ul, budget.RemainingWorkUnits); AssertSettled(f, snapshot);
    }

    // A round's lease ends when its answer is validated: the half-open probe of a recovering node answers the statistics round and the
    // node is eligible for the rank round at once, where a lease held until confirmation would keep every other call off it.
    [Fact]
    public async Task A_probe_that_answers_a_round_leaves_its_node_eligible_for_the_next()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); var snapshot = await f.PrepareAsync();
        var clock = new FakeTimeProvider(); var selector = new ReplicaSelector(clock); var first = Replica(snapshot, "call-a");
        for (var i = 0; i < ReplicaSelector.FailureThreshold; i++) selector.Acquire([first])!.Failed(TransportFailure());
        clock.Advance(ReplicaSelector.Suppression);
        var call = new SearchGroupCall(new EngineSearchCall(f.Pool), selector, f.Serving.Forge.GatewayReads);
        using var preferFirst = selector.Acquire([Replica(snapshot, "call-b")]);
        using var budget = Budget(); using var admission = await Admission(f, budget);
        var work = Assert.Single(SearchExecutionGroups.Create(snapshot, selector, budget, Search()).Work);

        var statistics = await call.StatisticsAsync(work, snapshot, budget, admission, budget.Allocate(100));
        Assert.Equal(SearchCallFailure.None, statistics.Failure); Assert.Single(f.First.StatisticsRequests); Assert.Equal(0, selector.Load(first));
        var rank = await call.RankAsync(work, snapshot, budget, admission, budget.Allocate(100), PreparedRankingRequest.Measure([statistics.Answer!]), statistics.Node!);
        Assert.Equal(SearchCallFailure.None, rank.Failure); Assert.Single(f.First.RankRequests); Assert.Empty(f.Second.RankRequests);
        Assert.Equal(0, selector.Load(first));
    }

    // A rank call's primary goes to the node that answered the group's statistics, here call-b, although call-b holds two more leases
    // than call-a. When the current read no longer qualifies that node (it left the group's replicas, or it is another incarnation at
    // the same ID) or the selector cannot lease it (its circuit is open), the primary selects among the eligible replicas. A rank call
    // whose primary fails over excludes the node that failed, as any call does.
    [Theory]
    [InlineData("eligible", "call-b")] [InlineData("not-eligible", "call-a")] [InlineData("restarted", "call-a")]
    [InlineData("suppressed", "call-a")] [InlineData("failover", "call-b,call-a")]
    public async Task A_rank_call_goes_first_to_the_node_that_answered_the_statistics(string shape, string nodes)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); var snapshot = await f.PrepareAsync();
        var selector = new ReplicaSelector(new FakeTimeProvider());
        var call = new SearchGroupCall(new EngineSearchCall(f.Pool), selector, f.Serving.Forge.GatewayReads);
        var statisticsNode = Replica(snapshot, "call-b");
        using var loadSecond = selector.Acquire([statisticsNode]); using var loadSecondAgain = selector.Acquire([statisticsNode]);
        if (shape == "restarted") statisticsNode = statisticsNode with { Incarnation = Guid.NewGuid() };
        if (shape == "suppressed")
            for (var i = 0; i < ReplicaSelector.FailureThreshold; i++) selector.Acquire([statisticsNode])!.Failed(TransportFailure());
        if (shape == "failover") f.Second.OnRank = (_, _) => throw TransportFailure();
        var current = shape == "not-eligible" ? snapshot with { Repositories = [snapshot.Repositories[0] with
            { Replicas = [.. snapshot.Repositories[0].Replicas.Where(x => x.Node.NodeId == "call-a")] }] } : snapshot;
        using var budget = Budget(); using var admission = await Admission(f, budget);
        var work = Assert.Single(SearchExecutionGroups.Create(snapshot, selector, budget, Search()).WithDiagnostics().Work);

        var rank = await call.RankAsync(work, current, budget, admission, budget.Allocate(400), PreparedRankingRequest.Measure([new()]), statisticsNode);
        Assert.Equal(SearchCallFailure.None, rank.Failure); Assert.NotNull(rank.Answer);
        Assert.Equal(nodes.Split(','), rank.Attempts.Select(x => x.NodeId!));
        Assert.Equal(nodes.Split(',')[^1], rank.Node!.NodeId);
        Assert.Equal(nodes.Split(',').Count(x => x == "call-a"), f.First.RankRequests.Count);
        Assert.Equal(nodes.Split(',').Count(x => x == "call-b"), f.Second.RankRequests.Count);
    }

    private static async Task<(SearchCallFailure Failure, bool Answered, IReadOnlyList<SearchAttemptDiagnostics> Attempts, bool Refreshed)> RoundAsync(
        CallFixture f, bool statisticsRound, SearchGroupWork work, PreparedCodeRead snapshot, ReadBudget budget, ReadAdmission.RequestLease admission, ulong units)
    {
        var result = statisticsRound ? Outcome(await f.Call.StatisticsAsync(work, snapshot, budget, admission, budget.Allocate(units)))
            : Outcome(await f.Call.RankAsync(work, snapshot, budget, admission, budget.Allocate(units), PreparedRankingRequest.Measure([new()]), Replica(snapshot, "call-a")));
        return (result.Failure, result.Answered, result.Attempts, result.RefreshedAuthority is not null);
    }
    private static (SearchCallFailure Failure, bool Answered, IReadOnlyList<SearchAttemptDiagnostics> Attempts, PreparedCodeRead? RefreshedAuthority,
        QueryError? InvalidQuery, IReadOnlyList<PartialReason> PartialReasons) Outcome<T>(RankingRoundResult<T> result) where T : class =>
        (result.Failure, result.Answer is not null, result.Attempts, result.RefreshedAuthority, result.InvalidQuery, result.PartialReasons);
    private static int Calls(QueryState state, bool statisticsRound) => statisticsRound ? state.StatisticsRequests.Count : state.RankRequests.Count;
    private static void AssertSettled(CallFixture f, PreparedCodeRead snapshot) =>
        Assert.All(snapshot.Repositories[0].Replicas, replica => Assert.Equal(0, f.Selector.Load(replica.Node)));
    private static EngineReadNode Replica(PreparedCodeRead snapshot, string nodeId) => snapshot.Repositories[0].Replicas.Single(x => x.Node.NodeId == nodeId).Node;
    private static NoSearchProgress NoProgress() => new() { Reason = PartialReason.Deadline, Execution = new() { WorkUnits = 30, PartialReasons = { PartialReason.Deadline } } };
    private static Task<ReadAdmission.RequestLease> Admission(CallFixture f, ReadBudget budget) =>
        new ReadAdmission(new()).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
    private static RpcException TransportFailure() => new(new(StatusCode.Unavailable, "Controlled transport loss."));
    private static TreeSearch Search() => new(new() { Literal = new() { Text = "needle" } }, new() { ResultType = SearchResultType.FileMatch, MaxRangesPerHit = 32,
        PageSize = 20, SnippetBytes = 512, MaxFileBytes = 8 * 1024 * 1024 });
    private static ReadBudget Budget() => new(new() { Deadline = TimeSpan.FromSeconds(10), MaximumWorkUnits = 1000 }, null, null, TestContext.Current.CancellationToken);

    // The planned request, except that building its RankModules request throws INVALID_ARGUMENT, before the call is dispatched.
    private sealed class RejectedBeforeDispatch(PreparedRankingRequest planned) : PreparedRankingRequest
    {
        internal override Task<SearchResponse> SendAsync(EngineSearchCall engine, EngineReadNode node, ExecutionBudget budget, Google.Protobuf.ByteString? position,
            DateTime deadline, Action dispatched, CancellationToken cancellationToken) =>
            planned.SendAsync(engine, node, budget, position, deadline, dispatched, cancellationToken);
        internal override SearchRequest Search(ExecutionBudget budget, Google.Protobuf.ByteString? position, ModuleRanking? ranking) =>
            planned.Search(budget, position, ranking);
        internal override ModuleStatisticsRequest Statistics(ExecutionBudget budget) => planned.Statistics(budget);
        internal override RankModulesRequest Rank(ExecutionBudget budget, MeasuredStatisticsParts parts) =>
            throw new RpcException(new(StatusCode.InvalidArgument, "Controlled rejection before dispatch."));
        internal override void CheckSearch(Google.Protobuf.ByteString? position, ModuleRanking ranking) => planned.CheckSearch(position, ranking);
        internal override void CheckRank(MeasuredStatisticsParts parts) => planned.CheckRank(parts);
    }
}
