using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Engine;
using Corfedo.Features.Search.Engine;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.History;
using Corfedo.Features.Search.Reads;
using Corfedo.Testing.Processes;
using Grpc.Core;
using Microsoft.Extensions.Time.Testing;
using static Corfedo.Features.Tests.Search.Execution.RankingRoundsWorld;
using static Corfedo.Testing.Hosting.Search.SearchWorld;

namespace Corfedo.Features.Tests.Search.Execution;

[Trait("Category", "Integration")]
public sealed class RankingRoundsReplicaTests
{
    // Each group's rank call goes to the replica that answered its statistics. The groups run one at a time; held leases steer their
    // statistics to call-a, call-a, call-b, call-b, ... and, before each rank call, put two leases on the replica that answered the
    // group's statistics, so that a primary selected by load would go to the other replica.
    [Fact]
    public async Task Each_group_ranks_on_the_replica_that_answered_its_statistics()
    {
        const int groups = 8;
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        var snapshot = Synthetic(await f.PrepareAsync(), groups);
        using var budget = Budget(); using var admission = await Admission(f, budget);
        var plan = Plan(snapshot, f.Selector, budget, Strategy()).WithDiagnostics();
        using var steer = new Steer(f.Selector, snapshot);
        static string Answering(ulong repository) => (repository - 1001) / 2 % 2 == 0 ? "call-a" : "call-b";
        static string Other(string node) => node == "call-a" ? "call-b" : "call-a";
        const ulong last = 1000 + groups;
        foreach (var state in new[] { f.First, f.Second })
        {
            var statistics = state.OnStatistics!; var rank = state.OnRank!;
            state.OnStatistics = (request, context) =>
            {
                // The next group's statistics, or after the last group the first rank call, see the leases held here.
                var repository = Repository(request);
                steer.Hold(repository == last ? Answering(1001) : Other(Answering(repository + 1)));
                return statistics(request, context);
            };
            state.OnRank = (request, context) =>
            {
                var repository = Repository(request);
                if (repository == last) steer.Release();
                else steer.Hold(Answering(repository + 1));
                return rank(request, context);
            };
        }
        steer.Hold(Other(Answering(1001)));
        using var execution = await ExecuteAsync(f, plan, snapshot, budget, admission, new() { ConcurrentGroups = 1 });
        var page = execution.Finish(snapshot);

        for (var repository = 1001ul; repository <= last; repository++)
        {
            Assert.Equal([Answering(repository)], Nodes(f, x => x.StatisticsRequests.Select(Repository), repository));
            Assert.Equal([Answering(repository)], Nodes(f, x => x.RankRequests.Select(Repository), repository));
        }
        Assert.Equal(Enumerable.Range(0, groups), execution.Groups.Select(x => x.Index));
        foreach (var group in execution.Groups)
        {
            Assert.Equal([(ModuleRankingRound.Statistics, 1), (ModuleRankingRound.Rank, 1)], group.Rounds!.Select(x => (x.Round, x.Pass)));
            Assert.Equal(Answering((ulong)plan.Work[group.Index].Group.Builds[0].RepositoryId), group.Rounds![0].Attempts[^1].NodeId);
            Assert.Equal(group.Rounds[0].Attempts[^1].NodeId, Assert.Single(group.Rounds[1].Attempts).NodeId);
        }
        var cut = Cut(Enumerable.Range(1001, groups).Select(x => (ulong)x));
        Assert.All(Sent(x => x.Requests, f), x => Assert.Equal(Ranking(cut, [Repository(x)]), Supplied(x)));
        Assert.Equal(cut.Take(20), page.Results.Select(x => (x.File.Position.RepositoryId, x.File.File.Path[..3])));
        Assert.All(snapshot.Repositories[0].Replicas, x => Assert.Equal(0, f.Selector.Load(x.Node)));
    }

    // When the replica that answered a group's statistics cannot be leased, the group's rank call selects among its eligible replicas:
    // here call-a answers both groups' statistics and then has its circuit opened by three transport failures, so both rank calls and
    // both searches go to call-b and every group is searched with the ranking.
    [Fact]
    public async Task A_rank_call_selects_another_replica_when_the_statistics_replica_cannot_be_leased()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        var snapshot = Synthetic(await f.PrepareAsync(), 2);
        var selector = new ReplicaSelector(new FakeTimeProvider());
        var call = new SearchGroupCall(new EngineSearchCall(f.Pool), selector, f.Serving.Forge.GatewayReads);
        using var budget = Budget(); using var admission = await Admission(f, budget);
        var plan = Plan(snapshot, selector, budget, Strategy());
        using var steer = new Steer(selector, snapshot);
        var arrived = 0;
        var statistics = f.First.OnStatistics!;
        f.First.OnStatistics = (request, context) =>
        {
            // Both groups' statistics have selected call-a once both arrive.
            if (Interlocked.Increment(ref arrived) == 2)
            {
                steer.Release();
                for (var i = 0; i < ReplicaSelector.FailureThreshold; i++)
                    selector.Acquire([steer.Node("call-a")])!.Failed(new RpcException(new(StatusCode.Unavailable, "Controlled transport loss.")));
            }
            return statistics(request, context);
        };
        steer.Hold("call-b");
        using var execution = await new SearchExecutor(call, new()).ExecuteAsync(plan, snapshot, 2 * 1024 * 1024, budget, admission);
        var page = execution.Finish(snapshot);

        Assert.Equal(2, f.First.StatisticsRequests.Count); Assert.Empty(f.Second.StatisticsRequests);
        Assert.Empty(f.First.RankRequests); Assert.Equal(new ulong[] { 1001, 1002 }, f.Second.RankRequests.Select(Repository).Order());
        Assert.Empty(f.First.Requests); Assert.Equal(new ulong[] { 1001, 1002 }, f.Second.Requests.Select(Repository).Order());
        var cut = Cut([1001, 1002]);
        Assert.All(f.Second.Requests, x => Assert.Equal(Ranking(cut, [Repository(x)]), Supplied(x)));
        Assert.Equal(cut.Take(20), page.Results.Select(x => (x.File.Position.RepositoryId, x.File.File.Path[..3])));
        Assert.DoesNotContain(page.Progress, x => x.State == SearchGroupState.Unavailable);
    }

    // A group's rank call goes first to the node that last answered the group. The groups run one at a time: leases held on call-b send
    // every statistics call to call-a, whose circuit opens before the rank round, so 1001's rank call in the first pass answers on
    // call-b. 1002 is lost on call-b, which discards the pass, and call-a's suppression ends. In the second pass 1001's rank call goes to
    // call-b, although its statistics node call-a can be leased again.
    [Fact]
    public async Task A_rank_call_after_a_discarded_pass_goes_to_the_node_that_last_answered_the_group()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        var snapshot = Synthetic(await f.PrepareAsync(), 3);
        var clock = new FakeTimeProvider(); var selector = new ReplicaSelector(clock);
        var call = new SearchGroupCall(new EngineSearchCall(f.Pool), selector, f.Serving.Forge.GatewayReads);
        using var budget = Budget(); using var admission = await Admission(f, budget);
        var plan = Plan(snapshot, selector, budget, Strategy()).WithDiagnostics();
        using var steer = new Steer(selector, snapshot);
        var statistics = f.First.OnStatistics!;
        f.First.OnStatistics = (request, context) =>
        {
            if (Repository(request) == 1003)
            {
                steer.Release();
                for (var i = 0; i < ReplicaSelector.FailureThreshold; i++)
                    selector.Acquire([steer.Node("call-a")])!.Failed(new RpcException(new(StatusCode.Unavailable, "Controlled transport loss.")));
            }
            return statistics(request, context);
        };
        var rank = f.Second.OnRank!;
        f.Second.OnRank = (request, context) =>
        {
            if (Repository(request) != 1002) return rank(request, context);
            clock.Advance(ReplicaSelector.Suppression);
            throw new RpcException(new(StatusCode.Internal, "Controlled engine failure."));
        };
        steer.Hold("call-b");
        using var execution = await new SearchExecutor(call, new() { ConcurrentGroups = 1 }).ExecuteAsync(plan, snapshot, 2 * 1024 * 1024, budget, admission);
        execution.Finish(snapshot);

        Assert.Equal([(ModuleRankingRound.Statistics, 1, "call-a", SearchAttemptOutcome.Ok), (ModuleRankingRound.Rank, 1, "call-b", SearchAttemptOutcome.Ok),
            (ModuleRankingRound.Rank, 2, "call-b", SearchAttemptOutcome.Ok)],
            Diagnosed(execution, plan, 1001).Rounds!.SelectMany(x => x.Attempts.Select(a => (x.Round, x.Pass, a.NodeId!, a.Outcome))));
        Assert.DoesNotContain(f.First.RankRequests, x => Repository(x) == 1001); Assert.Equal(2, f.Second.RankRequests.Count(x => Repository(x) == 1001));
        var cut = Cut([1001, 1003]); var searches = Sent(x => x.Requests, f).ToArray();
        Assert.Equal(new ulong[] { 1001, 1003 }, searches.Select(Repository).Order());
        Assert.All(searches, x => Assert.Equal(Ranking(cut, [Repository(x)]), Supplied(x)));
    }

    // The world's plan is the production plan: for the planned read each group's work returns the replicas computed at planning, one list
    // on every call; another read is qualified again in the rounds mode, so a replica that no longer serves the rounds drops out.
    [Fact]
    public async Task The_world_plan_keeps_the_planned_replicas_for_the_planned_read()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true);
        var snapshot = Synthetic(await f.PrepareAsync(), 2);
        using var budget = Budget();
        var plan = Plan(snapshot, f.Selector, budget, Strategy());
        Assert.True(plan.RoundsMode); Assert.Equal(2, plan.Work.Count);
        var withoutRounds = snapshot with { Repositories = [.. snapshot.Repositories.Select(route => route with { Replicas = [.. route.Replicas
            .Select(x => x.Node.NodeId == "call-b" ? x with { Node = x.Node with { ServesRankingRounds = false } } : x)] })] };
        foreach (var work in plan.Work)
        {
            var planned = work.Replicas(snapshot);
            Assert.Equal(["call-a", "call-b"], planned.Select(x => x.NodeId).Order());
            Assert.Same(planned, work.Replicas(snapshot));
            var copy = work.Replicas(snapshot with { });
            Assert.NotSame(planned, copy); Assert.Equal(planned, copy);
            Assert.Equal(["call-a"], work.Replicas(withoutRounds).Select(x => x.NodeId));
        }
    }

    // The rounds mode holds for every failover of the request: both groups plan with call-a and call-b, which serve the rounds, and call-b
    // then restarts as a node that does not. The failing group's statistics or rank call fails in transport on call-a; the refreshed read
    // lists only call-b besides it, so the group gets no failover call, leaves the corpus unavailable and is not searched. The other group
    // stays alone and searches on call-a without a supplied ranking.
    [Theory]
    [InlineData(ModuleRankingRound.Statistics)] [InlineData(ModuleRankingRound.Rank)]
    public async Task A_failover_in_the_rounds_mode_never_reaches_a_replica_that_does_not_serve_the_rounds(ModuleRankingRound round)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        var (read, failing) = await RankingRoundsFailureTests.TwoServedRepositoriesAsync(f);
        var other = (ulong)read.Repositories.Single(x => (ulong)x.RepositoryId != failing).RepositoryId;
        if (round == ModuleRankingRound.Statistics)
        {
            var statistics = f.First.OnStatistics!;
            f.First.OnStatistics = (request, context) => Repository(request) == failing ? throw TransportFailure() : statistics(request, context);
        }
        else
        {
            var rank = f.First.OnRank!;
            f.First.OnRank = (request, context) => Repository(request) == failing ? throw TransportFailure() : rank(request, context);
        }
        using var budget = Budget(); using var admission = await Admission(f, budget);
        using var preferFirst = RankingRoundsFailureTests.PreferFirst(f, read);
        var plan = Plan(read, f.Selector, budget, Strategy()).WithDiagnostics();
        Assert.True(plan.RunsRankingRounds);
        Assert.All(plan.Work, work => Assert.Equal([("call-a", true), ("call-b", true)], work.Replicas(read).Select(x => (x.NodeId, x.ServesRankingRounds))));
        await RestartWithoutRoundsAsync(f, f.SecondNode);
        using var execution = await ExecuteAsync(f, plan, read, budget, admission);
        var page = execution.Finish(read);

        Assert.Empty(f.Second.StatisticsRequests); Assert.Empty(f.Second.RankRequests); Assert.Empty(f.Second.Requests);
        Assert.Equal(round == ModuleRankingRound.Statistics ? 0 : 2, f.First.RankRequests.Count);
        Assert.Equal(GatewayRankingRoundsOutcome.FewerThanTwoGroups, execution.RankingRoundsOutcome);
        var search = Assert.Single(f.First.Requests);
        Assert.Equal(other, Repository(search)); Assert.Null(search.ModuleRanking);
        var lost = page.Progress.Single(x => x.GroupId == plan.Work.Single(w => (ulong)w.Group.Builds[0].RepositoryId == failing).Group.Id);
        Assert.Equal((SearchGroupState.Unavailable, SearchCallFailure.Unavailable), (lost.State, lost.Failure));
        Assert.NotEqual(SearchGroupState.Unavailable, Assert.Single(page.Progress, x => x.GroupId != lost.GroupId).State);
        var attempts = Diagnosed(execution, plan, failing).Rounds!.Single(x => x.Round == round).Attempts;
        Assert.Equal([("call-a", SearchAttemptOutcome.Unavailable), (null, SearchAttemptOutcome.Unavailable)], attempts.Select(x => (x.NodeId, x.Outcome)));
        Assert.Empty(Diagnosed(execution, plan, failing).Attempts);
    }

    // A search call that fails over after the rank round resends the group's supplied ranking unchanged: the failing group's Search fails
    // in transport on call-a and answers on call-b with the same modules and ranks, and the page is complete. The groups search one per
    // wave, so the first group's wave leaves work for its failover.
    [Fact]
    public async Task A_search_failover_resends_the_same_supplied_ranking()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register, rankingRounds: true); AnswerRounds(f);
        var (read, _) = await RankingRoundsFailureTests.TwoServedRepositoriesAsync(f);
        using var budget = Budget(); using var admission = await Admission(f, budget);
        using var preferFirst = RankingRoundsFailureTests.PreferFirst(f, read);
        var plan = Plan(read, f.Selector, budget, Strategy());
        var failing = (ulong)plan.Work[0].Group.Builds[0].RepositoryId;
        var search = f.First.OnCall!;
        f.First.OnCall = (request, context) => Repository(request) == failing ? throw TransportFailure() : search(request, context);
        using var execution = await ExecuteAsync(f, plan, read, budget, admission, new() { ConcurrentGroups = 1 });
        var page = execution.Finish(read);

        Assert.Equal(GatewayRankingRoundsOutcome.Ranked, execution.RankingRoundsOutcome);
        var cut = Cut(read.Repositories.Select(x => (ulong)x.RepositoryId));
        var first = Assert.Single(f.First.Requests, x => Repository(x) == failing); var failover = Assert.Single(f.Second.Requests);
        Assert.Equal(failing, Repository(failover));
        Assert.Equal(Ranking(cut, [failing]), Supplied(first)); Assert.NotEmpty(Supplied(first));
        Assert.NotNull(failover.ModuleRanking); Assert.Equal(Supplied(first), Supplied(failover));
        Assert.Equal(cut.Take(20), page.Results.Select(x => (x.File.Position.RepositoryId, x.File.File.Path[..3])));
        Assert.Equal(2, page.Progress.Count); Assert.DoesNotContain(page.Progress, x => x.State == SearchGroupState.Unavailable);
    }

    // Registers the node again as a new incarnation that does not serve the rounds, reports its placements ready and waits until the
    // Gateway's reads list it so for every repository.
    private static async Task RestartWithoutRoundsAsync(CallFixture f, RegisterNodeRequest registered)
    {
        var node = registered.Clone();
        node.Node.Incarnation = EngineGuid.ToBytes(Guid.NewGuid());
        Assert.True(node.SupportedProtocolVersions.Remove(EngineCompatibility.RankingRoundsProtocolVersion));
        var id = node.Node.NodeId;
        Assert.Equal(LifecycleDecision.Accepted, (await f.Serving.Control.Client.RegisterNodeAsync(node, f.Serving.Control.Headers(id, NodeRole.Search))).Decision);
        await f.Serving.ReportAsync(ServingFixture.Ready(await f.Serving.SnapshotAsync(node)));
        await Eventual.UntilAsync(async () => (await f.Serving.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead())).Repositories
            .All(route => route.Replicas.Any(x => x.Node.NodeId == id && !x.Node.ServesRankingRounds)), "the node without the rounds in the Gateway's reads");
    }

    // The nodes whose requests name the repository, in node order.
    private static string[] Nodes(CallFixture f, Func<QueryState, IEnumerable<ulong>> repositories, ulong repository) =>
        [.. new[] { ("call-a", f.First), ("call-b", f.Second) }.Where(x => repositories(x.Item2).Contains(repository)).Select(x => x.Item1)];

    // Two leases held on one replica, so that a primary that selects by load goes to the other; each Hold releases the previous ones.
    private sealed class Steer(ReplicaSelector selector, PreparedCodeRead read) : IDisposable
    {
        private readonly Lock _gate = new();
        private ReplicaSelector.Lease[] _held = [];

        public EngineReadNode Node(string nodeId) => read.Repositories[0].Replicas.Single(x => x.Node.NodeId == nodeId).Node;
        public void Hold(string nodeId)
        {
            lock (_gate)
            {
                Free();
                _held = [selector.Acquire([Node(nodeId)])!, selector.Acquire([Node(nodeId)])!];
            }
        }
        public void Release()
        {
            lock (_gate) Free();
        }
        public void Dispose() => Release();

        private void Free()
        {
            foreach (var lease in _held) lease.Dispose();
            _held = [];
        }
    }

    private static RpcException TransportFailure() => new(new(StatusCode.Unavailable, "Controlled transport loss."));
}
