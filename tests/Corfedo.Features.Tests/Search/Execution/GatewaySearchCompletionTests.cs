using Corfedo.Runtime.Changes;
using Microsoft.Extensions.DependencyInjection;
using Corfedo.Contracts.Execution;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Reads;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Postgres;
using Microsoft.EntityFrameworkCore;
using static Corfedo.Testing.Hosting.Search.SearchWorld;

namespace Corfedo.Features.Tests.Search.Execution;

[Trait("Category", "Integration")]
public sealed class GatewaySearchCompletionTests
{
    [Fact]
    public async Task Warm_pages_and_parallel_replay_use_no_database_state()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register);
        SetPages(f);
        await SearchWorld.WarmAsync(f);
        f.Commands.Reset();
        var root = await SearchAsync(f);
        AssertWarm(f.Commands);
        Assert.Equal(3, EngineOrderKeys.RelevanceOf(Assert.Single(root.Page.Results).File.Order));
        var parent = Tokens(f).Validate(root.Continuation!, Clock(f).DatabaseNow);
        f.Commands.Reset();
        var replay = await SearchAsync(f, root.Continuation);
        AssertWarm(f.Commands);
        Assert.Equal(2, EngineOrderKeys.RelevanceOf(Assert.Single(replay.Page.Results).File.Order));
        var parallel = await Task.WhenAll(SearchAsync(f, root.Continuation), SearchAsync(f, root.Continuation));
        Assert.All(parallel, x => Assert.Equal(replay.Continuation, x.Continuation));
        Assert.Equal(parent.ExpiresAt, Tokens(f).Validate(replay.Continuation!, Clock(f).DatabaseNow).ExpiresAt);
        var last = await SearchAsync(f, replay.Continuation);
        Assert.Null(last.Continuation);
        Assert.Equal(1, EngineOrderKeys.RelevanceOf(Assert.Single(last.Page.Results).File.Order));
        AssertWarm(f.Commands);
        for (var i = 0; i < 33; i++) Assert.NotNull((await SearchAsync(f)).Continuation);
        AssertWarm(f.Commands);
    }

    // Pages without a next confirm current access and return no continuation; a stopped page without a next is partial.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Terminal_pages_confirm_without_issuing_a_token(bool partial)
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register);
        f.First.OnCall = f.Second.OnCall = (request, _) =>
        {
            var page = Page(request); page.Page.Next = Google.Protobuf.ByteString.Empty;
            if (partial) page.Page.Execution.PartialReasons.Add(PartialReason.WorkLimit);
            return Task.FromResult(page);
        };
        await PrepareAsync(f); f.Commands.Reset(); var result = await SearchAsync(f); AssertWarm(f.Commands);
        Assert.Null(result.Continuation);
        Assert.Equal(partial ? SearchGroupState.Partial : SearchGroupState.CompleteExhausted, Assert.Single(result.Page.Progress).State);
    }

    // An access revision changing during execution rebuilds authority before delivery without repeating engine work.
    [Fact]
    public async Task Authority_change_rebuilds_before_signing_the_position()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register); SetPages(f);
        using var budget = Budget(); using var admission = await AdmissionAsync(f, budget);
        var original = await PrepareAsync(f); var plan = SearchExecutionGroups.Create(original, f.Selector, budget, new TreeSearch(Query(), Options()));
        using var execution = await Executor(f).ExecuteAsync(plan, original, 2 * 1024 * 1024, budget, admission);
        await using (var db = f.Serving.Forge.Identity.TenantDb())
            {
                (await db.TenantAccessStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++;
                await db.SaveAuthorityAsync();
            }
        await f.Serving.Forge.WaitForFeedAsync();
        var result = await Completion(f).CompleteAsync(execution, plan, original, budget);
        Assert.True(result.Read.Authority.TenantAccessRevision > original.Authority.TenantAccessRevision);
        Assert.Equal(1, f.First.Requests.Count + f.Second.Requests.Count);
        Assert.NotNull(result.Continuation);
    }

    // Actor disablement after an engine response denies page/token delivery and releases replica leases.
    [Fact]
    public async Task Disabled_actor_never_receives_a_page_or_token()
    {
        await using var f = await CallFixture.CreateAsync(TestOperations.Register); SetPages(f);
        using var budget = Budget(); using var admission = await AdmissionAsync(f, budget);
        var original = await PrepareAsync(f); var plan = SearchExecutionGroups.Create(original, f.Selector, budget, new TreeSearch(Query(), Options()));
        using (var execution = await Executor(f).ExecuteAsync(plan, original, 2 * 1024 * 1024, budget, admission))
        {
            await using (var db = f.Serving.Forge.Identity.SystemDb())
                {
                    (await db.Actors.SingleAsync(x => x.ActorId == f.Authority.ActorId, cancellationToken: TestContext.Current.CancellationToken)).State = Corfedo.Data.Entities.Identity.ActorState.Disabled;
                    await db.SaveAuthorityAsync();
                }
            await f.Serving.Forge.WaitForFeedAsync();
            Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => Completion(f).CompleteAsync(execution, plan, original, budget))).Code);
        }
        Assert.All(original.Repositories[0].Replicas, r => Assert.Equal(0, f.Selector.Load(r.Node)));
    }

    private static async Task<CompletedSearch> SearchAsync(CallFixture f, string? token = null)
    {
        using var budget = Budget(); using var admission = await AdmissionAsync(f, budget);
        var previous = token is null ? null : Tokens(f).Validate(token, Clock(f).DatabaseNow);
        var original = await PrepareAsync(f);
        var plan = SearchExecutionGroups.Create(original, f.Selector, budget, new TreeSearch(Query(), Options()));
        var after = previous is null ? null : Google.Protobuf.ByteString.CopyFrom(previous.Position);
        using var execution = await Executor(f).ExecuteAsync(plan, original, 2 * 1024 * 1024, budget, admission, after);
        return await Completion(f).CompleteAsync(execution, plan, original, budget, previous);
    }
    private static void AssertWarm(DatabaseCommandCapture capture, int commands = 0)
    {
        Assert.Equal(commands, capture.Commands.Count);
        Assert.Equal(0, capture.TransactionStarts); Assert.Equal(0, capture.TransactionCommits); Assert.Equal(0, capture.TransactionRollbacks);
    }
    private static void SetPages(CallFixture f) => f.First.OnCall = f.Second.OnCall = (request, _) => Task.FromResult(Page(request));
    // Ranked pages are controlled fixtures; PostgreSQL uses accepted artifacts and production READY/publication handlers.
    private static SearchResponse Page(SearchRequest request)
    {
        var rank = request.After.IsEmpty ? 3 : EngineOrderKeys.RelevanceOf(request.After) - 1;
        var result = FileResult(request, (int)rank);
        return new() { Page = new() { ResultType = request.Options.ResultType, Execution = new() { WorkUnits = 10 },
            Next = rank > 1 ? result.File.Order : Google.Protobuf.ByteString.Empty, Results = { result } } };
    }
    private static Task<PreparedCodeRead> PrepareAsync(CallFixture f) => f.Serving.Forge.GatewayReads.PrepareAsync(new PrepareCodeRead()).AsTask();
    private static SearchExecutor Executor(CallFixture f) => new(f.Call, new());
    private static GatewayContinuationTokens Tokens(CallFixture f) => new(f.Serving.Forge.Encryption, Corfedo.Testing.Execution.ActorOperation.Context(f.Authority));
    private static SearchCompletion Completion(CallFixture f) => new(f.Serving.Forge.GatewayReads, Tokens(f), Clock(f));
    private static ChangeFeedClock Clock(CallFixture f) => f.Serving.Forge.GatewayServices.GetRequiredService<ChangeFeedClock>();
    private static ReadBudget Budget() => new(new() { Deadline = TimeSpan.FromSeconds(10) }, null, null, default);
    private static Task<ReadAdmission.RequestLease> AdmissionAsync(CallFixture f, ReadBudget budget) =>
        new ReadAdmission(new()).EnterAsync(f.Serving.Tenant, f.Serving.Forge.Identity.Actor, budget);
    private static SearchAst Query() => new() { MatchAll = new() };
    private static SearchOptions Options() => new() { ResultType = SearchResultType.FileMatch, MaxRangesPerHit = 32, PageSize = 1, SnippetBytes = 512, MaxFileBytes = 8 * 1024 * 1024 };
}
