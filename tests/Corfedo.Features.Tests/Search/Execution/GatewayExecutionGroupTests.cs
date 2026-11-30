using static Corfedo.Testing.Application.Search.ExecutionRoutes;
using Corfedo.Contracts.Execution;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Reads;
using Grpc.Core;
using Corfedo.Features.Engine;
using Corfedo.Features.Search.Engine;

namespace Corfedo.Features.Tests.Search.Execution;

[Trait("Category", "Unit")]
public sealed class GatewayExecutionGroupTests
{
    // A common READY replica serves the whole logical group; nodes holding only separate subsets are never whole-group alternates.
    [Fact]
    public void Common_node_groups_once_and_requires_full_replica_coverage()
    {
        var common = Node("common"); var alternate = Node("alternate"); var first = Node("first"); var second = Node("second");
        var snapshot = Snapshot(Route(1, [common, alternate, first], 2), Route(2, [common, alternate, second], 3));
        using var budget = Budget(); var plan = SearchExecutionGroups.Create(snapshot, new(), budget, Search);
        Assert.Empty(plan.UnavailableRepositories); var group = Assert.Single(plan.Groups);
        Assert.Equal(new long[] { 1, 2 }, group.Builds.Select(x => x.RepositoryId)); Assert.Equal(2, group.Builds.Count);
        Assert.Equal(new[] { "alternate", "common" }, group.EligibleReplicas(snapshot).Select(x => x.NodeId).Order());
        var subsets = snapshot with { Repositories = snapshot.Repositories.Select(x => x with
            { Replicas = x.Replicas.Where(r => r.Node.NodeId is "first" or "second").ToArray() }).ToArray() };
        Assert.Empty(group.EligibleReplicas(subsets));
    }

    // Greedy overlapping coverage assigns each repository exactly once; a busier equivalent coverage loses the tie without changing build identities.
    [Fact]
    public void Greedy_coverage_is_disjoint_and_uses_local_load()
    {
        var busy = Node("busy"); var free = Node("free"); var selector = new ReplicaSelector();
        var snapshot = Snapshot(Route(1, [busy]), Route(2, [busy, free]), Route(3, [free]));
        using var lease = selector.Acquire([busy]); using var budget = Budget();
        var plan = SearchExecutionGroups.Create(snapshot, selector, budget, Search);
        Assert.Equal(new long[] { 2, 3 }, plan.Groups[0].Builds.Select(x => x.RepositoryId));
        Assert.Equal(new long[] { 1, 2, 3 }, plan.Groups.SelectMany(x => x.Builds).Select(x => x.RepositoryId).Order());
        Assert.Equal(2, plan.Groups.Count); Assert.All(plan.Groups, x => Assert.NotEmpty(x.EligibleReplicas(snapshot)));
    }

    // Equal coverage/load has randomized ties, so independent queries do not always begin with the same physical node.
    [Fact]
    public void Equivalent_coverage_ties_do_not_concentrate_on_one_node()
    {
        var snapshot = Snapshot(Route(1, [Node("a")]), Route(2, [Node("b")])); var first = new HashSet<long>();
        using var budget = Budget(); var selector = new ReplicaSelector();
        for (var i = 0; i < 64; i++) first.Add(SearchExecutionGroups.Create(snapshot, selector, budget, Search).Groups[0].Builds[0].RepositoryId);
        Assert.Equal(2, first.Count);
    }

    // A build pin covers all partitions, and shared replicas can serve the full group in one request.
    [Fact]
    public void Build_pins_cover_large_builds_without_splitting_groups()
    {
        var node = Node("all"); var snapshot = Snapshot(Route(1, [node], 600), Route(2, [node], 500),
            Route(3, [node], 3401), Route(4, [node]));
        using var budget = Budget(); var plan = SearchExecutionGroups.Create(snapshot, new(), budget, Search);
        var group = Assert.Single(plan.Groups); Assert.Empty(plan.UnavailableRepositories);
        var wire = Request(group, snapshot);
        Assert.Equal(new ulong[] { 1, 2, 3, 4 }, wire.Builds.RepositoryIds);
        Assert.True(wire.CalculateSize() < 1024);
        Assert.Single(group.EligibleReplicas(snapshot));
    }

    // A 10000-repository metadata fixture spans more than one fan-out wave; planning retains every build once instead of truncating to the concurrency cap.
    [Fact]
    public void Ten_thousand_repositories_are_all_grouped_across_more_than_sixteen_nodes()
    {
        var nodes = Enumerable.Range(0, 20).Select(i => Node("node" + i)).ToArray();
        var snapshot = Snapshot(Enumerable.Range(1, 10000).Select(i => Route(i, [nodes[(i - 1) / 500]])).ToArray());
        using var budget = Budget(); var plan = SearchExecutionGroups.Create(snapshot, new(), budget, Search);
        Assert.Equal(20, plan.Groups.Count); Assert.Empty(plan.UnavailableRepositories);
        Assert.Equal(Enumerable.Range(1, 10000).Select(x => (long)x), plan.Groups.SelectMany(x => x.Builds).Select(x => x.RepositoryId).Order());
        Assert.All(plan.Groups, group => { Assert.Equal(500, group.Builds.Count); Assert.Single(group.EligibleReplicas(snapshot)); Assert.True(Request(group, snapshot).CalculateSize() < 4 * 1024 * 1024); });
    }

    // Missing builds, absent complete replicas and passively suppressed nodes remain explicit unavailable coverage; another healthy replica still permits planning.
    [Fact]
    public void Unavailable_members_are_reported_without_losing_available_scope()
    {
        var failed = Node("failed"); var healthy = Node("healthy"); var selector = new ReplicaSelector();
        for (var i = 0; i < ReplicaSelector.FailureThreshold; i++)
        { using var lease = selector.Acquire([failed]); lease!.Failed(new RpcException(new(StatusCode.Unavailable, "controlled"))); }
        var snapshot = Snapshot(Route(1, []) with { BuildId = null }, Route(2, []), Route(3, [failed]), Route(4, [failed, healthy]));
        using var budget = Budget(); var plan = SearchExecutionGroups.Create(snapshot, selector, budget, Search);
        Assert.Equal(new long[] { 1, 2, 3 }, plan.UnavailableRepositories); Assert.Equal(4, Assert.Single(Assert.Single(plan.Groups).Builds).RepositoryId);
    }

    // Every group's request carries the read's whole repository scope, unavailable repositories included, with the group's own build
    // pins, so the groups a node answers rank modules alike; a group outside the read is refused.
    [Fact]
    public void Every_group_request_carries_the_whole_read_scope_with_its_own_pins()
    {
        var snapshot = Snapshot(Route(1, [Node("a")]), Route(2, [Node("b")]), Route(3, []));
        using var budget = Budget(); var plan = SearchExecutionGroups.Create(snapshot, new(), budget, Search);
        Assert.Equal(2, plan.Groups.Count); Assert.Equal([3L], plan.UnavailableRepositories);
        foreach (var group in plan.Groups)
        {
            var request = Request(group, snapshot);
            Assert.Equal(new ulong[] { 1, 2, 3 }, request.Scope.RepositoryIds);
            Assert.Equal(EngineGuid.ToBytes(snapshot.Authority.TenantId), request.Scope.TenantId);
            Assert.Equal(group.Builds.Select(x => (ulong)x.RepositoryId), request.Builds.RepositoryIds);
        }
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() =>
            Request(plan.Groups[0], snapshot with { Repositories = [snapshot.Repositories[2]] })).Code);
    }

    // Frozen pins ignore assignment numbers but reject changed artifacts, commits, attempts, partitions, builds, ownership and missing group members.
    [Theory]
    [InlineData("assignment", true)] [InlineData("artifact", false)] [InlineData("commit", false)] [InlineData("attempt", false)]
    [InlineData("partition", false)] [InlineData("build", false)] [InlineData("tenant", false)] [InlineData("deleted", false)]
    public void Alternate_qualification_requires_identical_content_pins(string change, bool eligible)
    {
        var node = Node("qualified"); var snapshot = Snapshot(Route(1, [node], 2), Route(2, [node]));
        using var budget = Budget(); var group = Assert.Single(SearchExecutionGroups.Create(snapshot, new(), budget, Search).Groups);
        var route = snapshot.Repositories[0]; var shard = route.Shards[0];
        var changed = change switch
        {
            "assignment" => shard with { AssignmentRevision = shard.AssignmentRevision + 1 },
            "artifact" => shard with { ArtifactId = Guid.NewGuid() }, "commit" => shard with { Commit = new('b', 40) },
            "attempt" => shard with { Attempt = 2 }, "partition" => shard with { Ordinal = 1 }, _ => shard
        };
        var current = snapshot with
        {
            Authority = snapshot.Authority with { TenantId = change == "tenant" ? Guid.NewGuid() : snapshot.Authority.TenantId },
            Repositories = change == "deleted" ? [route] : [route with
            {
                BuildId = change == "build" ? Guid.NewGuid() : route.BuildId,
                Replicas = [route.Replicas[0] with { Shards = [changed, route.Shards[1]] }]
            }, snapshot.Repositories[1]]
        };
        Assert.Equal(eligible, group.EligibleReplicas(current).Count == 1);
    }

    // Engine request mutation cannot alter a group's frozen pins, intent or opaque cursor; the wire ceiling remains distinct and explicitly enforced.
    [Fact]
    public void Requests_copy_frozen_pins_and_enforce_generated_message_size()
    {
        var snapshot = Snapshot(Route(1, [Node("node")], 2)); using var budget = Budget();
        var group = Assert.Single(SearchExecutionGroups.Create(snapshot, new(), budget, Search).Groups);
        var query = new SearchAst { Literal = new() { Text = "needle" } }; var options = new SearchOptions { ResultType = SearchResultType.FileMatch, MaxRangesPerHit = 32, PageSize = 20, SnippetBytes = 512 };
        var cursor = EngineOrderKeys.File(3, new() { RepositoryId = 1 });
        var request = new TreeSearch(query, options).Request(group, snapshot, new() { DeadlineMs = 1000, MaxWorkUnits = 100 }, cursor);
        query.Literal.Text = "mutated"; options.PageSize = 1;
        Assert.Equal("needle", request.Query.Literal.Text); Assert.Equal(20u, request.Options.PageSize); Assert.Equal(cursor, request.After);
        var pins = request.Builds.Clone();
        request.Builds.Attempts[0] += 1; request.Builds.BuildIds = EngineGuid.ToBytes(Guid.NewGuid());
        Assert.Equal(pins, Request(group, snapshot).Builds);
        Assert.Equal(EngineGuid.ToBytes(snapshot.Repositories[0].BuildId!.Value), Request(group, snapshot).Builds.Pins()[0].Build.BuildId);
        Assert.Equal(FailureCode.ResourceExhausted, Assert.Throws<OperationFailure>(() => new TreeSearch(
            new() { Literal = new() { Text = new('x', 4 * 1024 * 1024) } }, options).Request(group, snapshot, new())).Code);
    }

    // Cancellation and an oversized logical scope stop planning explicitly; neither can yield a truncated apparently complete plan.
    [Fact]
    public void Cancelled_and_oversized_planning_fail_explicitly()
    {
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        using var budget = new ReadBudget(new(), null, null, cancelled.Token);
        Assert.ThrowsAny<OperationCanceledException>(() => SearchExecutionGroups.Create(Snapshot(Route(1, [Node("node")])), new(), budget, Search));
        using var available = Budget(); var node = Node("many");
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => SearchExecutionGroups.Create(
            Snapshot(Enumerable.Range(1, 10001).Select(i => Route(i, [node])).ToArray()), new(), available, Search)).Code);
    }

    private static readonly TreeSearch Search = new(new() { MatchAll = new() }, new() { PageSize = 20, SnippetBytes = 512 });
    private static SearchRequest Request(SearchExecutionGroup group, PreparedCodeRead read) => Search.Request(group, read, new() { DeadlineMs = 1000, MaxWorkUnits = 1024 });
    private static ReadBudget Budget() => new(new() { Deadline = TimeSpan.FromMinutes(1), MaximumDeadline = TimeSpan.FromMinutes(1) }, null, null, CancellationToken.None);
}
