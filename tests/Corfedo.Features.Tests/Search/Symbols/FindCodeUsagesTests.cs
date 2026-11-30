using static Corfedo.Testing.Hosting.Search.SearchWorld;
using static Corfedo.Testing.Application.Search.ReadEventsCapture;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.History;
using Corfedo.Features.Search.Engine;

namespace Corfedo.Features.Tests.Search.Symbols;

[Trait("Category", "Integration")]
public sealed class FindCodeUsagesTests
{
    // Files with uses in file order after the request's position, up to the page size; a full page with later files carries next.
    private static FindUsagesResponse Usages(FindUsagesRequest request, uint files, PartialReason? stop = null)
    {
        var pin = request.Builds.Pins()[0];
        var first = request.After.IsEmpty ? 0u : EngineOrderKeys.PositionOf(request.After).FileOrdinal + 1;
        var ordinals = Enumerable.Range((int)first, (int)Math.Min(request.PageSize, files - first)).Select(x => (uint)x).ToArray();
        var page = new FindUsagesPage { Execution = new() { WorkUnits = 10 } };
        page.Results.Add(ordinals.Select(ordinal => new FileSearchResult
        {
            FileLength = 20, File = new() { Build = pin.Clone(), Path = $"src/F{ordinal}.cs" },
            Position = new() { RepositoryId = pin.RepositoryId, FileOrdinal = ordinal },
            Order = EngineOrderKeys.Uses(new() { RepositoryId = pin.RepositoryId, FileOrdinal = ordinal }),
            ContentMatch = new() { Ranges = { new ByteRange { Start = 2, End = 9 } } }
        }));
        if (stop is { } reason) page.Execution.PartialReasons.Add(reason);
        if (ordinals.Length > 0 && (ordinals[^1] + 1 < files || stop is not null)) page.Next = page.Results[^1].Order;
        return new() { Page = page };
    }

    // The first page sends the name, path regex and resolved language to the engine, returns the uses in file order with the declarations
    // of the name and marks its repository as declaring it, and continues after its last hit. A continuation has no declarations and
    // looks up declarations in the page's repositories only. Read events have the usage kind without a search mode or route.
    [Fact]
    public async Task Pages_continue_after_the_last_hit_with_declarations_on_the_first()
    {
        var capture = Capture();
        await using var f = await FixtureAsync(TestOperations.Register, capture);
        f.AnswerReads();
        f.First.OnFindUsages = f.Second.OnFindUsages = (request, _) => Task.FromResult(Usages(request, 3));
        var gateway = f.Serving.Forge.Search(false, InvocationChannel.Mcp);

        var first = await gateway.InvokeAsync(new FindCodeUsagesRequest { Name = "Example", Language = "C#", PathRegex = "^src/", Options = new() { PageSize = 2 } },
            f.Authority, TestContext.Current.CancellationToken);
        var sent = Assert.Single(f.First.UsageRequests.Concat(f.Second.UsageRequests));
        Assert.Equal(("Example", "^src/", "csharp", 2u, true), (sent.Name, sent.PathRegex, sent.Language, sent.PageSize, sent.After.IsEmpty));
        Assert.Equal(CodeSearchStatus.Complete, first.Page.Status);
        Assert.Equal(["src/F0.cs", "src/F1.cs"], first.Page.Results.Cast<CodeFileSearchResult>().Select(x => x.Path));
        Assert.NotNull(first.Page.Continuation);
        Assert.Equal(("Example", 1, true), (Assert.Single(first.Declarations).Symbol!.Name, first.DeclaringRepositories, first.DeclaringRepositoriesExact));
        Assert.Equal([f.Serving.RepositoryId], first.DeclaringPageRepositories); Assert.True(first.DeclaringPageRepositoriesExact);
        var lookup = Assert.Single(f.First.LookupRequests.Concat(f.Second.LookupRequests));
        Assert.Equal(("Example", CaseMode.Yes), (lookup.Name.ExactMatch.Text, lookup.Name.ExactMatch.CaseMode));
        var read = capture.Messages.Last();
        Assert.Equal((GatewayReadCompletedKind.Usages, GatewayReadCompletedOutcome.Success, 2L), (read.Kind, read.Outcome, read.ResultCount));

        foreach (var state in new[] { f.First, f.Second }) { state.UsageRequests.Clear(); state.LookupRequests.Clear(); }
        var next = await gateway.InvokeAsync(new FindCodeUsagesRequest { Name = "Example", Language = "C#", PathRegex = "^src/", Options = new() { PageSize = 2 },
            Continuation = first.Page.Continuation }, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(1u, EngineOrderKeys.PositionOf(Assert.Single(f.First.UsageRequests.Concat(f.Second.UsageRequests)).After).FileOrdinal);
        Assert.Equal("src/F2.cs", Assert.IsType<CodeFileSearchResult>(Assert.Single(next.Page.Results)).Path);
        Assert.Null(next.Page.Continuation);
        Assert.Empty(next.Declarations); Assert.Null(next.DeclaringRepositories);
        Assert.Equal([f.Serving.RepositoryId], next.DeclaringPageRepositories); Assert.True(next.DeclaringPageRepositoriesExact);
        Assert.Equal([(ulong)f.Serving.RepositoryId], Assert.Single(f.First.LookupRequests.Concat(f.Second.LookupRequests)).Scope.RepositoryIds);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new FindCodeUsagesRequest
            { Name = "Other", Language = "C#", PathRegex = "^src/", Options = new() { PageSize = 2 }, Continuation = first.Page.Continuation },
            f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, capture);
    }

    // A page the budget stopped continues after the last file it examined and names the stop. When the first lookup finds more
    // declarations than it reads, a lookup in the page's repositories decides the marks within the rest of the request's deadline.
    [Fact]
    public async Task A_budget_stop_continues_and_an_incomplete_lookup_is_checked_in_the_page_repositories()
    {
        var captured = Capture();
        await using var f = await FixtureAsync(TestOperations.Register, captured);
        f.AnswerReads();
        var answer = f.First.OnLookup!; var lookups = 0;
        f.First.OnLookup = f.Second.OnLookup = async (request, context) =>
        {
            var reply = await answer(request, context);
            reply.Page.HasMore = Interlocked.Increment(ref lookups) == 1;
            return reply;
        };
        f.First.OnFindUsages = f.Second.OnFindUsages = async (request, _) =>
        {
            await Task.Delay(500, TestContext.Current.CancellationToken);
            return Usages(request, 3, PartialReason.WorkLimit);
        };
        var page = await f.Serving.Forge.Search(false, InvocationChannel.Mcp).InvokeAsync(new FindCodeUsagesRequest { Name = "Example",
            Options = new() { PageSize = 1, DeadlineMilliseconds = 3000 } }, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(CodeSearchStatus.Complete, page.Page.Status); Assert.Contains(SearchPartialReason.WorkLimit, page.Page.Execution!.PartialReasons);
        Assert.Single(page.Page.Results); Assert.NotNull(page.Page.Continuation);
        Assert.Equal((false, 1), (page.DeclaringRepositoriesExact, page.DeclaringRepositories));
        Assert.Equal([f.Serving.RepositoryId], page.DeclaringPageRepositories); Assert.True(page.DeclaringPageRepositoriesExact);
        Assert.Equal(2, lookups);
        Assert.InRange(f.First.LookupRequests.Concat(f.Second.LookupRequests).Min(x => x.Budget.DeadlineMs), 1u, 2500u);
        // The usage step's engine deadline ends a response reserve before the operation's.
        Assert.InRange(Assert.Single(f.First.UsageRequests.Concat(f.Second.UsageRequests)).Budget.DeadlineMs,
            1u, 3000u - (uint)EngineStepDeadline.MaximumResponseReserve.TotalMilliseconds);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // A path regular expression the engine does not run fails the usage search as an invalid argument with the search's message and
    // without a failover.
    [Fact]
    public async Task A_path_regex_the_engine_does_not_run_is_an_invalid_argument()
    {
        var captured = Capture();
        await using var f = await FixtureAsync(TestOperations.Register, captured);
        f.AnswerReads();
        f.First.OnFindUsages = f.Second.OnFindUsages = (_, _) => Task.FromResult(new FindUsagesResponse { InvalidQuery = new() { Reason = QueryError.InvalidRegex } });
        var error = await Assert.ThrowsAsync<OperationFailure>(() => f.Serving.Forge.Search(false, InvocationChannel.Mcp).InvokeAsync(
            new FindCodeUsagesRequest { Name = "Example", PathRegex = "[", Options = new() { PageSize = 2 } }, f.Authority, TestContext.Current.CancellationToken).AsTask());
        Assert.Equal((FailureCode.InvalidArgument, "The regular expression is not valid or is too complex."), (error.Code, error.Message));
        Assert.Single(f.First.UsageRequests.Concat(f.Second.UsageRequests));
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // Names other than one identifier and scope text other than scope qualifiers are rejected before any engine call.
    [Fact]
    public async Task Names_and_scope_text_are_validated_before_the_engine_is_called()
    {
        var captured = Capture();
        await using var f = await FixtureAsync(TestOperations.Register, captured);
        var gateway = f.Serving.Forge.Search(false, InvocationChannel.Mcp);
        foreach (var request in new FindCodeUsagesRequest[] { new() { Name = "pay.Charge" }, new() { Name = "1st" }, new() { Name = "Charge", ScopeQuery = "billing" },
                     new() { Name = "Charge", ScopeQuery = "file:^src/" }, new() { Name = "Charge", Language = "klingon" } })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(request, f.Authority,
                TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Empty(f.First.UsageRequests.Concat(f.Second.UsageRequests));
        Assert.Empty(f.First.LookupRequests.Concat(f.Second.LookupRequests));
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }
}
