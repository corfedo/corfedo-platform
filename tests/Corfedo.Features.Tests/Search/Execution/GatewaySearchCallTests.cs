using static Corfedo.Testing.Hosting.Search.SearchWorld;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.Diagnostics;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Engine;

namespace Corfedo.Features.Tests.Search.Execution;

[Trait("Category", "Integration")]
public sealed class GatewaySearchCallTests
{
    // A warm authenticated engine call preserves exact pins, retains one admission/confirmation SQL pair, and credits work/selection only after validation and confirmation.
    [Fact]
    public async Task Warm_call_preserves_pins_authority_and_accounted_work()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register);
        var initial = await f.PrepareAsync();
        foreach (var replica in initial.Repositories[0].Replicas) using (f.Pool.Get(replica.Node)) { }
        f.Commands.Reset(); using var budget = Budget(TestContext.Current.CancellationToken);
        using var admission = await new ReadAdmission(new()).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
        var snapshot = await f.PrepareAsync(); var plan = SearchExecutionGroups.Create(snapshot, f.Selector, budget, Search()); var group = Assert.Single(plan.Groups);
        using var execution = await new SearchExecutor(f.Call, new()).ExecuteAsync(plan, snapshot, 2 * 1024 * 1024, budget, admission);
        // Without requested diagnostics no attempt is recorded.
        Assert.Empty(execution.Groups);
        var confirmed = await f.Serving.Forge.GatewayReads.ConfirmAsync(new ConfirmCodeRead { Snapshot = execution.ConfirmationInput, AllowScopeReduction = true }, TestContext.Current.CancellationToken);
        var merged = execution.Finish(confirmed);
        Assert.Equal(990ul, budget.RemainingWorkUnits); Assert.Null(merged.Next);
        Assert.Empty(f.Commands.Commands);
        Assert.Equal(0, f.Commands.TransactionStarts); Assert.Equal(0, f.Commands.TransactionCommits);
        Assert.All(snapshot.Repositories[0].Replicas, replica => Assert.Equal(0, f.Selector.Load(replica.Node)));
        var sent = Assert.Single(f.First.Requests.Concat(f.Second.Requests));
        Assert.Equal(1000ul, sent.Budget.MaxWorkUnits); Assert.Single(sent.Builds.RepositoryIds);
        Assert.Equal(EngineGuid.ToBytes(snapshot.Repositories[0].BuildId!.Value), sent.Builds.Pins()[0].Build.BuildId);
        Assert.Equal((ulong)f.Serving.RepositoryId, Assert.Single(sent.Scope.RepositoryIds));
    }

    // Exactly one transport failover rechecks PostgreSQL, sends identical scope/pins/query/cursor, and charges the uncertain primary plus the accounted alternate within one work budget.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Transport_retry_is_single_exact_and_shares_work(bool secondFails)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register); var snapshot = await f.PrepareAsync();
        var query = Query(); var options = Options();
        f.First.OnCall = (_, _) => { query.Literal = new() { Text = "changed" }; options.PageSize = 1; throw TransportFailure(); };
        if (secondFails) f.Second.OnCall = (_, _) => throw TransportFailure();
        using var preferFirst = f.Selector.Acquire([snapshot.Repositories[0].Replicas.Single(x => x.Node.NodeId == "call-b").Node]);
        using var budget = Budget(TestContext.Current.CancellationToken); using var admission = await new ReadAdmission(new()).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
        var strategy = new TreeSearch(query, options); var plan = SearchExecutionGroups.Create(snapshot, f.Selector, budget, strategy); var work = Assert.Single(plan.Work); var cursor = EngineOrderKeys.File(3, new() { RepositoryId = 1 });
        using var response = await f.Call.ExecuteAsync(work, snapshot, budget, admission, budget.Allocate(400), cursor, ranking: null);
        Assert.NotNull(response.RefreshedAuthority);
        var first = Assert.Single(f.First.Requests); var second = Assert.Single(f.Second.Requests);
        Assert.Equal(first.Scope, second.Scope); Assert.Equal(first.Builds, second.Builds); Assert.Equal(first.Query, second.Query); Assert.Equal(first.Options, second.Options); Assert.Equal(cursor, second.After);
        Assert.Equal(400ul, second.Budget.MaxWorkUnits);
        if (secondFails) { Assert.Equal(SearchCallFailure.Unavailable, response.Failure); Assert.Equal(200ul, budget.RemainingWorkUnits); }
        else
        {
            var merge = new SearchMerge(plan, 2 * 1024 * 1024); merge.Add(work.Group, response.Page!); response.AccountValidatedPage();
            Assert.Equal(590ul, budget.RemainingWorkUnits); Assert.Null(response.Page);
        }
    }

    // A transport failure and its failover are both recorded in order: the failed node without engine times, the answering node with the engine's queue and compute times.
    [Fact]
    public async Task Failed_attempt_and_its_failover_are_recorded_per_node()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register); var snapshot = await f.PrepareAsync();
        f.First.OnCall = (_, _) => throw TransportFailure();
        f.Second.OnCall = (request, _) => Task.FromResult(new SearchResponse { Page = new()
            { ResultType = request.Options.ResultType, Execution = new() { WorkUnits = 10, QueueUs = 40, ComputeUs = 1250 } } });
        using var preferFirst = f.Selector.Acquire([snapshot.Repositories[0].Replicas.Single(x => x.Node.NodeId == "call-b").Node]);
        using var budget = Budget(TestContext.Current.CancellationToken); using var admission = await new ReadAdmission(new()).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
        var plan = SearchExecutionGroups.Create(snapshot, f.Selector, budget, Search()).WithDiagnostics();
        using var response = await f.Call.ExecuteAsync(Assert.Single(plan.Work), snapshot, budget, admission, budget.Allocate(400), searchAfter: null, ranking: null);
        Assert.Collection(response.Attempts,
            failed =>
            {
                Assert.Equal(SearchAttemptOutcome.Unavailable, failed.Outcome); Assert.Null(failed.EngineQueueUs); Assert.Null(failed.EngineComputeUs);
                Assert.Single(f.First.Requests); Assert.Equal(f.FirstNode.Node.NodeId, failed.NodeId);
            },
            answered =>
            {
                Assert.Equal(SearchAttemptOutcome.Ok, answered.Outcome); Assert.Equal(f.SecondNode.Node.NodeId, answered.NodeId);
                Assert.Equal(40, answered.EngineQueueUs); Assert.Equal(1250, answered.EngineComputeUs);
                Assert.True(answered.CallUs > 0);
            });
    }

    // Every call failure reports the attempt outcome of the same meaning.
    [Fact]
    public void Every_call_failure_maps_to_an_attempt_outcome()
    {
        foreach (var failure in Enum.GetValues<SearchCallFailure>())
            Assert.Equal(failure == SearchCallFailure.None ? nameof(SearchAttemptOutcome.Ok) : failure.ToString(), SearchAttemptClock.Outcome(failure).ToString());
    }

    // A replica losing exact READY during the failed primary cannot receive the retry; unattempted work is returned and the group stays unavailable.
    [Fact]
    public async Task Retry_cannot_use_readiness_removed_during_primary_call()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register); var snapshot = await f.PrepareAsync();
        f.First.OnCall = async (_, _) =>
        {
            var report = ServingFixture.Ready(await f.Serving.SnapshotAsync(f.SecondNode)); report.Artifacts[0].State = PlacementState.Failed;
            await f.Serving.ReportAsync(report);
            await f.Serving.Forge.WaitForReadStateAsync();
            throw TransportFailure();
        };
        using var preferFirst = f.Selector.Acquire([snapshot.Repositories[0].Replicas.Single(x => x.Node.NodeId == "call-b").Node]);
        using var budget = Budget(TestContext.Current.CancellationToken); using var admission = await new ReadAdmission(new()).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
        var work = Assert.Single(SearchExecutionGroups.Create(snapshot, f.Selector, budget, Search()).Work);
        using var response = await f.Call.ExecuteAsync(work, snapshot, budget, admission, budget.Allocate(400), searchAfter: null, ranking: null);
        Assert.Equal(SearchCallFailure.Unavailable, response.Failure); Assert.Single(f.First.Requests); Assert.Empty(f.Second.Requests);
        Assert.Equal(600ul, budget.RemainingWorkUnits);
    }

    // Engine validation, authentication, work, deadline, cancellation and internal failures never trigger a transport retry or passive transport suppression.
    [Fact]
    public async Task Non_transport_failures_do_not_retry_or_penalize_the_node()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register); var snapshot = await f.PrepareAsync();
        using var preferFirst = f.Selector.Acquire([snapshot.Repositories[0].Replicas.Single(x => x.Node.NodeId == "call-b").Node]);
        foreach (var status in new[] { StatusCode.InvalidArgument, StatusCode.PermissionDenied, StatusCode.ResourceExhausted,
            StatusCode.DeadlineExceeded, StatusCode.Cancelled, StatusCode.Internal })
        {
            f.First.OnCall = (_, _) => throw new RpcException(new(status, "Controlled engine failure."));
            using var budget = Budget(TestContext.Current.CancellationToken); using var admission = await new ReadAdmission(new()).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
            var work = Assert.Single(SearchExecutionGroups.Create(snapshot, f.Selector, budget, Search()).Work);
            using var response = await f.Call.ExecuteAsync(work, snapshot, budget, admission, budget.Allocate(400), searchAfter: null, ranking: null);
            Assert.NotEqual(SearchCallFailure.None, response.Failure); Assert.Equal(600ul, budget.RemainingWorkUnits);
        }
        Assert.Equal(6, f.First.Requests.Count); Assert.Empty(f.Second.Requests);
        Assert.Equal(0, f.Selector.Load(snapshot.Repositories[0].Replicas.Single(x => x.Node.NodeId == "call-a").Node));
    }

    [Fact]
    public async Task Missing_pin_result_retries_a_covering_replica_with_returned_work()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register);
        var snapshot = await f.PrepareAsync();
        using var preferFirst = f.Selector.Acquire([snapshot.Repositories[0].Replicas.Single(x => x.Node.NodeId == "call-b").Node]);
        f.First.OnCall = (_, _) => Task.FromResult(new SearchResponse { MissingBuilds = new() });
        using var budget = Budget(TestContext.Current.CancellationToken);
        using var admission = await new ReadAdmission(new()).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
        var work = Assert.Single(SearchExecutionGroups.Create(snapshot, f.Selector, budget, Search()).Work);
        using var response = await f.Call.ExecuteAsync(work, snapshot, budget, admission, budget.Allocate(1000), searchAfter: null, ranking: null);
        Assert.NotNull(response.Page);
        Assert.Single(f.First.Requests);
        Assert.Equal(1000UL, Assert.Single(f.Second.Requests).Budget.MaxWorkUnits);
        response.AccountValidatedPage();
        Assert.Equal(990UL, budget.RemainingWorkUnits);
    }

    // A complete execution returns its unused work; a partial one keeps the whole debit.
    [Theory]
    [InlineData(false, 990UL)] [InlineData(true, 0UL)]
    public async Task Unused_work_returns_when_the_execution_has_no_partial_reason(bool partial, ulong remaining)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register);
        var snapshot = await f.PrepareAsync();
        SearchResponse Response(SearchRequest request)
        {
            var page = new SearchPage { ResultType = request.Options.ResultType, Execution = new() { WorkUnits = 10 } };
            if (partial) page.Execution.PartialReasons.Add(PartialReason.WorkLimit);
            return new() { Page = page };
        }
        f.First.OnCall = (request, _) => Task.FromResult(Response(request));
        f.Second.OnCall = (request, _) => Task.FromResult(Response(request));
        using var budget = Budget(TestContext.Current.CancellationToken);
        using var admission = await new ReadAdmission(new()).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
        var plan = SearchExecutionGroups.Create(snapshot, f.Selector, budget, Search());
        var work = Assert.Single(plan.Work);
        using var response = await f.Call.ExecuteAsync(work, snapshot, budget, admission, budget.Allocate(1000), searchAfter: null, ranking: null);
        new SearchMerge(plan, 2 * 1024 * 1024).Add(work.Group, response.Page!);
        response.AccountValidatedPage();
        Assert.Equal(remaining, budget.RemainingWorkUnits);
    }

    // A step that stopped before it committed a candidate answers no_progress: the group is not searched, with the stop as its failure
    // and the engine's reasons, keeps its whole debit and does not fail over. An inconsistent no_progress answer is a rejection.
    [Theory]
    [InlineData(PartialReason.Deadline, SearchCallFailure.Deadline)] [InlineData(PartialReason.WorkLimit, SearchCallFailure.ResourceLimit)]
    [InlineData(PartialReason.OutputTruncated, SearchCallFailure.ResourceLimit)] [InlineData(PartialReason.Cancelled, SearchCallFailure.Cancelled)]
    [InlineData(PartialReason.FilePolicySkip, SearchCallFailure.Rejected)]
    public async Task No_progress_is_not_searched_without_failover(PartialReason reason, SearchCallFailure failure)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register); var snapshot = await f.PrepareAsync();
        f.First.OnCall = f.Second.OnCall = (_, _) => Task.FromResult(new SearchResponse { NoProgress = new() { Reason = reason,
            Execution = new() { WorkUnits = 30, PartialReasons = { reason } } } });
        using var budget = Budget(TestContext.Current.CancellationToken); using var admission = await new ReadAdmission(new()).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
        var work = Assert.Single(SearchExecutionGroups.Create(snapshot, f.Selector, budget, Search()).Work);
        using var response = await f.Call.ExecuteAsync(work, snapshot, budget, admission, budget.Allocate(400), searchAfter: null, ranking: null);
        Assert.Null(response.Page); Assert.Equal(failure, response.Failure);
        Assert.Equal(failure == SearchCallFailure.Rejected ? [] : [reason], response.PartialReasons);
        Assert.Single(f.First.Requests.Concat(f.Second.Requests)); Assert.Equal(600ul, budget.RemainingWorkUnits);
    }

    // Cancelling an in-flight RPC releases request/node/replica admission, keeps uncertain work charged and leaves unallocated work untouched without issuing a second call.
    [Fact]
    public async Task Cancellation_releases_permits_and_unused_retry_work()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register); var snapshot = await f.PrepareAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.First.OnCall = async (_, context) => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, context.CancellationToken); return new(); };
        using var preferFirst = f.Selector.Acquire([snapshot.Repositories[0].Replicas.Single(x => x.Node.NodeId == "call-b").Node]);
        using var cancellation = new CancellationTokenSource(); using var budget = Budget(cancellation.Token);
        var gate = new ReadAdmission(new()); using var admission = await gate.EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
        var work = Assert.Single(SearchExecutionGroups.Create(snapshot, f.Selector, budget, Search()).Work);
        var pending = f.Call.ExecuteAsync(work, snapshot, budget, admission, budget.Allocate(400), searchAfter: null, ranking: null);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Empty(f.Second.Requests); Assert.Equal(600ul, budget.RemainingWorkUnits);
        var firstNode = snapshot.Repositories[0].Replicas.Single(x => x.Node.NodeId == "call-a").Node;
        Assert.Equal(0, f.Selector.Load(firstNode));
        using var fresh = Budget(TestContext.Current.CancellationToken); using var next = await gate.EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, fresh);
        using var nodePermit = await next.EnterNodeAsync(firstNode.NodeId);
    }

    // Refusal before any RPC refunds the primary; an oversized primary allocation fails without a call or leaked debit.
    [Fact]
    public async Task Pre_dispatch_admission_and_reservation_failures_do_not_charge_work()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register); var snapshot = await f.PrepareAsync();
        using var preferFirst = f.Selector.Acquire([snapshot.Repositories[0].Replicas.Single(x => x.Node.NodeId == "call-b").Node]);
        using var budget = Budget(TestContext.Current.CancellationToken); var gate = new ReadAdmission(new() { ActivePerNode = 1, QueuedPerNode = 0 });
        using var admission = await gate.EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
        using var occupied = await admission.EnterNodeAsync("call-a");
        var work = Assert.Single(SearchExecutionGroups.Create(snapshot, f.Selector, budget, Search()).Work);
        using var refused = await f.Call.ExecuteAsync(work, snapshot, budget, admission, budget.Allocate(400), searchAfter: null, ranking: null);
        Assert.Equal(SearchCallFailure.ResourceLimit, refused.Failure); Assert.Equal(1000ul, budget.RemainingWorkUnits);
        Assert.Equal(FailureCode.ResourceExhausted, (await Assert.ThrowsAsync<OperationFailure>(() =>
            f.Call.ExecuteAsync(work, snapshot, budget, admission, budget.Allocate(1001), searchAfter: null, ranking: null))).Code);
        Assert.Equal(1000ul, budget.RemainingWorkUnits); Assert.Empty(f.First.Requests); Assert.Empty(f.Second.Requests);
    }

    private static RpcException TransportFailure() => new(new(StatusCode.Unavailable, "Controlled transport loss."));
    private static SearchAst Query() => new() { MatchAll = new() };
    private static SearchOptions Options() => new() { ResultType = SearchResultType.FileMatch, MaxRangesPerHit = 32, PageSize = 20, SnippetBytes = 512, MaxFileBytes = 8 * 1024 * 1024 };
    private static TreeSearch Search() => new(Query(), Options());
    private static ReadBudget Budget(CancellationToken ct = default) => new(new() { Deadline = TimeSpan.FromSeconds(10), MaximumWorkUnits = 1000 }, null, null, ct);

}
