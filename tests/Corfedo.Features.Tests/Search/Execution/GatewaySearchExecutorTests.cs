using Corfedo.Contracts.Execution;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Reads;
using Grpc.Core;
using static Corfedo.Testing.Hosting.Search.SearchWorld;
using Corfedo.Features.Search.Engine;

namespace Corfedo.Features.Tests.Search.Execution;

[Trait("Category", "Integration")]
public sealed class GatewaySearchExecutorTests
{
    // Nineteen controlled groups execute in waves of three, with no scope truncation, duplicate primary coverage or unbounded concurrency; merged ranks and accounted work cover all groups.
    [Fact]
    public async Task All_groups_run_in_bounded_waves_and_merge_deterministically()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register); using var budget = Budget(TestContext.Current.CancellationToken);
        var (snapshot, plan) = Groups(await f.PrepareAsync(), 19, f.Selector, budget);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0; var maximum = 0; var started = 0; var gate = new object();
        f.First.OnCall = f.Second.OnCall = async (request, context) =>
        {
            lock (gate) { maximum = Math.Max(maximum, ++active); if (++started == 3) entered.TrySetResult(); }
            try { await release.Task.WaitAsync(context.CancellationToken); return Page(request, (long)request.Builds.RepositoryIds[0]); }
            finally { lock (gate) active--; }
        };
        var limits = new ReadExecutionOptions { ConcurrentGroups = 3 };
        using var admission = await new ReadAdmission(limits).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
        var pending = new SearchExecutor(f.Call, limits).ExecuteAsync(plan, snapshot, 2 * 1024 * 1024, budget, admission);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); Assert.Equal(3, f.First.Requests.Count + f.Second.Requests.Count); release.TrySetResult();
        using var execution = await pending;
        var result = execution.Finish(snapshot); Assert.Equal(3, maximum); Assert.Equal(19, result.Results.Count);
        Assert.Equal(Enumerable.Range(1001, 19).Reverse().Select(x => (long)x), result.Results.Select(x => EngineOrderKeys.RelevanceOf(x.File.Order)));
        Assert.Null(result.Next); Assert.Equal(190ul, result.Execution!.WorkUnits);
        Assert.Equal(810ul, budget.RemainingWorkUnits);
        Assert.Equal(Enumerable.Range(1001, 19).Select(x => (ulong)x), f.First.Requests.Concat(f.Second.Requests).SelectMany(x => x.Builds.RepositoryIds).Order());
        Assert.All(result.Progress, x => Assert.Equal(SearchGroupState.CompleteExhausted, x.State));
        Assert.All(snapshot.Repositories[0].Replicas, x => Assert.Equal(0, f.Selector.Load(x.Node)));
    }

    [Fact]
    public async Task Full_wave_primaries_receive_their_shares_without_unfunded_retries()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register);
        using var budget = Budget(TestContext.Current.CancellationToken);
        var (snapshot, plan) = Groups(await f.PrepareAsync(), 2, f.Selector, budget);
        f.First.OnCall = f.Second.OnCall = (_, _) => throw new RpcException(new(StatusCode.Unavailable, "Controlled transport failure."));
        using var admission = await new ReadAdmission(new()).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
        using var execution = await new SearchExecutor(f.Call, new()).ExecuteAsync(plan, snapshot, 2 * 1024 * 1024, budget, admission);
        var requests = f.First.Requests.Concat(f.Second.Requests).ToArray();
        Assert.Equal(2, requests.Length);
        Assert.All(requests, request => Assert.Equal(500ul, request.Budget.MaxWorkUnits));
        Assert.Equal(0ul, budget.RemainingWorkUnits);
        Assert.All(execution.Finish(snapshot).Progress, group => Assert.Equal(SearchGroupState.Unavailable, group.State));
    }

    // Less than one work unit per group is an explicit resource-limited contribution, not silently complete empty coverage; the executor never dispatches over its allowance.
    [Fact]
    public async Task Insufficient_work_remains_explicit_without_overallocation()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register); using var budget = Budget(TestContext.Current.CancellationToken, work: 1);
        var (snapshot, plan) = Groups(await f.PrepareAsync(), 3, f.Selector, budget);
        using var admission = await new ReadAdmission(new()).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
        using var execution = await new SearchExecutor(f.Call, new()).ExecuteAsync(plan, snapshot, 2 * 1024 * 1024, budget, admission);
        var result = execution.Finish(snapshot);
        Assert.Empty(f.First.Requests); Assert.Empty(f.Second.Requests); Assert.Empty(result.Results);
        Assert.All(result.Progress, x => { Assert.Equal(SearchGroupState.Unavailable, x.State); Assert.Equal(SearchCallFailure.ResourceLimit, x.Failure); });
        Assert.Equal(1ul, budget.RemainingWorkUnits);
    }

    // Every page executes all current groups after the same rank; partial and unavailable groups contribute fresh status and work.
    [Fact]
    public async Task Keyset_pages_execute_all_groups_and_charge_current_attempts()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register); using var firstBudget = Budget(TestContext.Current.CancellationToken);
        var options = Options(); options.PageSize = 2;
        var (snapshot, plan) = Groups(await f.PrepareAsync(), 3, f.Selector, firstBudget, new(Query(), options));
        f.First.OnCall = f.Second.OnCall = (request, _) =>
        {
            var id = request.Builds.RepositoryIds[0];
            if (id == 1003) throw new RpcException(new(StatusCode.PermissionDenied, "Controlled refusal."));
            var page = request.After.IsEmpty ? (id == 1001 ? Page(request, 30) : Page(request, 20, 19)) : (id == 1001 ? Page(request) : Page(request, 19));
            if (id == 1001) page.Page.Execution.PartialReasons.Add(PartialReason.WorkLimit);
            return Task.FromResult(page);
        };
        using var admission = await new ReadAdmission(new()).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, firstBudget);
        using var first = await new SearchExecutor(f.Call, new()).ExecuteAsync(plan, snapshot, 2 * 1024 * 1024, firstBudget, admission);
        var initial = first.Finish(snapshot); Assert.Equal(new long[] { 30, 20 }, initial.Results.Select(x => EngineOrderKeys.RelevanceOf(x.File.Order)));
        using var budget = Budget(TestContext.Current.CancellationToken); using var nextAdmission = await new ReadAdmission(new()).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
        using var next = await new SearchExecutor(f.Call, new()).ExecuteAsync(plan, snapshot, 2 * 1024 * 1024, budget, nextAdmission, SearchRankComparer.Position(initial.Results[^1]));
        var result = next.Finish(snapshot); Assert.Equal(19, EngineOrderKeys.RelevanceOf(Assert.Single(result.Results).File.Order));
        Assert.Equal(6, f.First.Requests.Count + f.Second.Requests.Count); Assert.InRange(budget.RemainingWorkUnits, 0UL, 980UL);
        Assert.Contains(result.Progress, x => x.State == SearchGroupState.Partial && x.PartialReasons.Contains(PartialReason.WorkLimit));
        Assert.Contains(result.Progress, x => x.State == SearchGroupState.Unavailable && x.Failure == SearchCallFailure.Unauthorized);
        Assert.Equal(20ul, result.Execution!.WorkUnits); Assert.Null(result.Next);
    }

    // Output truncation without a next is partial and the last page; its full primary allocation stays charged.
    [Fact]
    public async Task Truncation_without_cursor_keeps_the_full_primary_debit()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register); using var budget = Budget(TestContext.Current.CancellationToken);
        var snapshot = await f.PrepareAsync(); var plan = SearchExecutionGroups.Create(snapshot, f.Selector, budget, new TreeSearch(Query(), Options()));
        f.First.OnCall = f.Second.OnCall = (request, _) =>
        { var page = Page(request, 1); page.Page.Execution.PartialReasons.Add(PartialReason.OutputTruncated); return Task.FromResult(page); };
        using var admission = await new ReadAdmission(new()).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
        using var execution = await new SearchExecutor(f.Call, new()).ExecuteAsync(plan, snapshot, 2 * 1024 * 1024, budget, admission);
        var confirmed = await f.Serving.Forge.GatewayReads.ConfirmAsync(new ConfirmCodeRead { Snapshot = execution.ConfirmationInput, AllowScopeReduction = true }, TestContext.Current.CancellationToken);
        var result = execution.Finish(confirmed);
        Assert.Equal(SearchGroupState.Partial, Assert.Single(result.Progress).State);
        Assert.Null(result.Next); Assert.Equal(0ul, budget.RemainingWorkUnits);
    }

    // A group that answers without progress is not searched: it reports its stop and reasons, keeps its full debit and holds no
    // frontier, while the other group's page continues from its next.
    [Fact]
    public async Task A_group_without_progress_is_not_searched_and_the_page_continues()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register); using var budget = Budget(TestContext.Current.CancellationToken);
        var (snapshot, plan) = Groups(await f.PrepareAsync(), 2, f.Selector, budget);
        f.First.OnCall = f.Second.OnCall = (request, _) =>
        {
            if (request.Builds.RepositoryIds[0] == 1001)
                return Task.FromResult(new SearchResponse { NoProgress = new() { Reason = PartialReason.Deadline,
                    Execution = new() { WorkUnits = 7, PartialReasons = { PartialReason.Deadline } } } });
            var page = Page(request, 5, 4); page.Page.Next = page.Page.Results[^1].File.Order; return Task.FromResult(page);
        };
        using var admission = await new ReadAdmission(new()).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
        using var execution = await new SearchExecutor(f.Call, new()).ExecuteAsync(plan, snapshot, 2 * 1024 * 1024, budget, admission);
        var result = execution.Finish(snapshot);
        Assert.Equal(new long[] { 5, 4 }, result.Results.Select(x => EngineOrderKeys.RelevanceOf(x.File.Order)));
        Assert.Equal(result.Results[^1].File.Order, result.Next);
        var stopped = result.Progress.Single(x => x.GroupId == plan.Groups.Single(g => g.Builds[0].RepositoryId == 1001).Id);
        Assert.Equal((SearchGroupState.Unavailable, SearchCallFailure.Deadline), (stopped.State, stopped.Failure));
        Assert.Equal([PartialReason.Deadline], stopped.PartialReasons);
        Assert.Equal(2, f.First.Requests.Count + f.Second.Requests.Count); Assert.Equal(1, execution.RepositoriesSearched());
        Assert.Equal(490ul, budget.RemainingWorkUnits);
    }

    // A query the engine does not run fails the search as an invalid argument with its message and no page: its groups' work is
    // returned, their replicas are released without a failover, and later waves do not start.
    [Fact]
    public async Task A_query_the_engine_does_not_run_fails_the_search_and_returns_its_work()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register); using var budget = Budget(TestContext.Current.CancellationToken);
        var (snapshot, plan) = Groups(await f.PrepareAsync(), 3, f.Selector, budget);
        f.First.OnCall = f.Second.OnCall = (_, _) => Task.FromResult(new SearchResponse { InvalidQuery = new() { Reason = QueryError.NoTerms } });
        var limits = new ReadExecutionOptions { ConcurrentGroups = 2 };
        using var admission = await new ReadAdmission(limits).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
        var error = await Assert.ThrowsAsync<OperationFailure>(() => new SearchExecutor(f.Call, limits).ExecuteAsync(plan, snapshot, 2 * 1024 * 1024, budget, admission));
        Assert.Equal((FailureCode.InvalidArgument, CodeQueryParser.NotRun(QueryError.NoTerms).Message), (error.Code, error.Message));
        Assert.Equal(2, f.First.Requests.Count + f.Second.Requests.Count); Assert.Equal(1000ul, budget.RemainingWorkUnits);
        Assert.All(snapshot.Repositories[0].Replicas, x => Assert.Equal(0, f.Selector.Load(x.Node)));
    }

    // Cancelling a full wave releases every sibling's selection/node permit and prevents later waves from starting, even when several RPCs are blocked concurrently.
    [Fact]
    public async Task Cancellation_releases_entire_wave_and_prevents_later_dispatch()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register); using var cancellation = new CancellationTokenSource(); using var budget = Budget(cancellation.Token);
        var (snapshot, plan) = Groups(await f.PrepareAsync(), 5, f.Selector, budget);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var started = 0;
        f.First.OnCall = f.Second.OnCall = async (_, context) =>
        { if (Interlocked.Increment(ref started) == 2) entered.TrySetResult(); await Task.Delay(Timeout.Infinite, context.CancellationToken); return new(); };
        var limits = new ReadExecutionOptions { ConcurrentGroups = 2 };
        using var admission = await new ReadAdmission(limits).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
        var pending = new SearchExecutor(f.Call, limits).ExecuteAsync(plan, snapshot, 2 * 1024 * 1024, budget, admission);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(2, f.First.Requests.Count + f.Second.Requests.Count); Assert.Equal(600ul, budget.RemainingWorkUnits);
        Assert.All(snapshot.Repositories[0].Replicas, x => Assert.Equal(0, f.Selector.Load(x.Node)));
    }

    // Invalid engine metadata aborts the merge and releases all successful sibling leases, including responses not yet consumed by the merge loop.
    [Fact]
    public async Task Invalid_page_releases_all_wave_results()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register); using var budget = Budget(TestContext.Current.CancellationToken);
        var (snapshot, plan) = Groups(await f.PrepareAsync(), 3, f.Selector, budget);
        f.First.OnCall = f.Second.OnCall = (request, _) =>
        { var page = Page(request, 1); if (request.Builds.RepositoryIds[0] == 1001) page.Page.Results[0].File.Position.RepositoryId = 999; return Task.FromResult(page); };
        using var admission = await new ReadAdmission(new()).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
        Assert.Equal(FailureCode.Unavailable, (await Assert.ThrowsAsync<OperationFailure>(() => new SearchExecutor(f.Call, new()).ExecuteAsync(plan, snapshot, 2 * 1024 * 1024, budget, admission))).Code);
        Assert.Equal(3, f.First.Requests.Count + f.Second.Requests.Count);
        Assert.All(snapshot.Repositories[0].Replicas, x => Assert.Equal(0, f.Selector.Load(x.Node)));
    }

    // Final access reduction suppresses removed hits and aggregates without refilling; a later wider confirmation cannot restore an already removed repository.
    [Fact]
    public async Task Observed_delivery_reduction_is_monotonic()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register); using var budget = Budget(TestContext.Current.CancellationToken);
        var (snapshot, plan) = Groups(await f.PrepareAsync(), 2, f.Selector, budget);
        f.First.OnCall = f.Second.OnCall = (request, _) => Task.FromResult(Page(request, (long)request.Builds.RepositoryIds[0]));
        using var admission = await new ReadAdmission(new()).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
        using var execution = await new SearchExecutor(f.Call, new()).ExecuteAsync(plan, snapshot, 2 * 1024 * 1024, budget, admission);
        var reduced = execution.Finish(snapshot with { Repositories = [snapshot.Repositories[0]] });
        Assert.True(reduced.ScopeReduced); Assert.Equal(1001ul, Assert.Single(reduced.Results).File.Position.RepositoryId);
        Assert.Null(reduced.Execution);
        Assert.Equal(1001ul, Assert.Single(execution.Finish(snapshot).Results).File.Position.RepositoryId);
    }

    // Synthetic repository/build metadata isolates wave behavior; real enrolled endpoint credentials come from the shared PostgreSQL fixture. It does not attest READY for these synthetic builds.
    private static (PreparedCodeRead Snapshot, SearchExecutionPlan Plan) Groups(PreparedCodeRead real, int count, ReplicaSelector selector, ReadBudget budget,
        TreeSearch? strategy = null)
    {
        strategy ??= new(Query(), Options());
        var source = real.Repositories[0];
        var routes = Enumerable.Range(1001, count).Select(id =>
        {
            var shards = source.Shards.Select(x => x with { ArtifactId = Guid.NewGuid() }).ToArray();
            return source with { RepositoryId = id, BuildId = Guid.NewGuid(), Shards = shards,
                Replicas = source.Replicas.Select(x => x with { Shards = shards }).ToArray() };
        }).ToArray();
        var snapshot = real with { Repositories = routes };
        // One group per route, planned over the whole read.
        return (snapshot, SearchExecutionGroups.Plan([.. routes.Select(route => Assert.Single(SearchExecutionGroups.Groups(snapshot with { Repositories = [route] },
            selector, budget)))], [], snapshot, strategy));
    }
    private static SearchResponse Page(SearchRequest request, params long[] ranks) => new()
    {
        Page = new() { ResultType = request.Options.ResultType, Execution = new() { WorkUnits = 10 },
            Results = { ranks.Select(rank => new SearchResult { File = new() { FileLength = 12,
                File = new() { Build = request.Builds.Pins()[0], Path = "src/code.cs" },
                Position = new() { RepositoryId = request.Builds.RepositoryIds[0], FileOrdinal = (uint)rank },
                Order = EngineOrderKeys.File(rank, new() { RepositoryId = request.Builds.RepositoryIds[0], FileOrdinal = (uint)rank }) } }) } }
    };
    private static SearchAst Query() => new() { MatchAll = new() };
    private static SearchOptions Options() => new() { ResultType = SearchResultType.FileMatch, MaxRangesPerHit = 32, PageSize = 20, SnippetBytes = 512, MaxFileBytes = 8 * 1024 * 1024 };
    private static ReadBudget Budget(CancellationToken ct = default, ulong work = 1000) => new(new() { Deadline = TimeSpan.FromSeconds(10), MaximumWorkUnits = work }, null, null, ct);
}
