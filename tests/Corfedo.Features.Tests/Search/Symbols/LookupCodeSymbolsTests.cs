using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Data.Entities.Identity;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.History;
using Corfedo.Testing.Processes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using static Corfedo.Testing.Hosting.Search.SearchWorld;
using static Corfedo.Testing.Application.Search.ReadEventsCapture;
using static Corfedo.Features.Tests.Search.Symbols.SymbolLookupFixture;
using Corfedo.Contracts.Repositories;
using Corfedo.Features.Engine;
using Corfedo.Features.Search.Engine;

namespace Corfedo.Features.Tests.Search.Symbols;

[Trait("Category", "Integration")]
public sealed class LookupCodeSymbolsTests
{
    [Fact]
    public async Task Warm_lookup_hydrates_exact_symbol_references_with_one_shared_allowance()
    {
        var captured = Capture();
        await using var f = await CreateAsync(captured, new() { MaximumWorkUnits = 100, MaximumSnippetBytes = 8, MaximumPageSize = 2 }, observeSessions: true);
        var route = (await f.PrepareAsync()).Repositories.Single(); await WarmAsync(f);
        var open = -1;
        f.First.OnHydrate = f.Second.OnHydrate = async (input, context) =>
        {
            open = await f.Serving.Forge.Observation.Probe.OpenConnectionsAsync(context.CancellationToken);
            return Hydrate(input);
        };
        f.Commands.Reset();
        var result = await f.Serving.Forge.Search(false).InvokeAsync(new LookupCodeSymbolsRequest()
        {
            Name = "Example", Kind = CodeSymbolKind.Class,
            Options = new() { PageSize = 100, SnippetBytes = 100, MaximumWorkUnits = 1000 }
        }, f.Authority, TestContext.Current.CancellationToken);
        AssertWarm(f);
        Assert.Equal(0, open);
        Assert.Equal(CodeSearchStatus.Complete, result.Status);
        Assert.Equal(30ul, result.Execution!.WorkUnits);
        var match = Assert.Single(result.Matches);
        Assert.Equal(CodeReadStatus.Found, match.Status);
        Assert.Equal((await f.RepositoryNameAsync(), f.Serving.RepositoryId, route.Revision), (match.Source.Repository, match.Source.RepositoryId, match.Source.Revision));
        Assert.Equal(2u, match.Symbol!.Id);
        Assert.Equal("Example", match.Symbol.Name);
        Assert.Equal(CodeSymbolKind.Class, match.Symbol.Kind);
        Assert.Equal(0u, match.Symbol.ParentId);
        Assert.Equal(new CodeByteRange { Start = 3, End = 8 }, match.Symbol.Bytes);
        var search = Assert.Single(f.First.LookupRequests.Concat(f.Second.LookupRequests));
        Assert.Equal(2u, search.PageSize);
        Assert.Equal(100ul, search.Budget.MaxWorkUnits);
        Assert.Equal("Example", search.Name.ExactMatch.Text);
        Assert.Equal(CaseMode.Yes, search.Name.ExactMatch.CaseMode);
        Assert.Equal(SymbolKind.Class, search.Kind);
        var hydrate = Assert.Single(f.First.HydrateRequests.Concat(f.Second.HydrateRequests));
        Assert.Equal(90ul, hydrate.Budget.MaxWorkUnits);
        Assert.Equal(8u, hydrate.SnippetBytes);
        Assert.Equal(search.Builds, hydrate.Builds); Assert.Equal(search.Builds.RepositoryIds[0], Assert.Single(hydrate.Targets).File.RepositoryId);
        Assert.Equal(EngineGuid.ToBytes(route.BuildId!.Value), hydrate.Builds.Pins()[0].Build.BuildId);
        var recorded = Assert.Single(captured.Messages);
        Assert.Equal(GatewayReadCompletedKind.SymbolLookup, recorded.Kind);
        Assert.False(recorded.RecordsHistory);
        Assert.Null(recorded.Search);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    [Theory]
    [InlineData(false, "permission")]
    [InlineData(true, "permission")]
    [InlineData(false, "actor")]
    [InlineData(true, "actor")]
    [InlineData(false, "deletion")]
    [InlineData(true, "deletion")]
    public async Task Access_is_rechecked_before_hydration_and_before_delivery(bool duringHydrate, string fence)
    {
        var captured = Capture();
        await using var f = await CreateAsync(captured);
        if (duringHydrate) f.First.OnHydrate = f.Second.OnHydrate = async (input, _) => { await Revoke(); return Hydrate(input); };
        else f.First.OnLookup = f.Second.OnLookup = async (input, _) => { await Revoke(); return LookupReply(input); };
        var error = await Assert.ThrowsAsync<OperationFailure>(() => f.Serving.Forge.Search(false)
            .InvokeAsync(new LookupCodeSymbolsRequest { Name = "Example" }, f.Authority, TestContext.Current.CancellationToken).AsTask());
        Assert.Equal(FailureCode.PermissionDenied, error.Code);
        Assert.Equal(duringHydrate ? 1 : 0, f.First.HydrateRequests.Count + f.Second.HydrateRequests.Count);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);

        async Task Revoke()
        {
            if (fence == "actor")
            {
                await using var db = f.Serving.Forge.Identity.SystemDb();
                var actor = await db.Actors.SingleAsync(x => x.ActorId == f.Authority.ActorId);
                actor.State = ActorState.Disabled;
                actor.SecurityRevision++;
                await db.SaveAuthorityAsync();
            }
            else if (fence == "permission")
            {
                await using var db = f.Serving.Forge.Identity.TenantDb();
                (await db.Memberships.SingleAsync(x => x.ActorId == f.Authority.ActorId)).Role = MembershipRole.Member;
                (await db.TenantAccessStates.SingleAsync()).Revision++;
                await db.SaveAuthorityAsync();
            }
            else
            {
                await using var db = f.Serving.Forge.Identity.TenantDb();
                var revision = await db.Repositories.Select(x => x.Revision).SingleAsync();
                await f.Serving.Forge.Gateway(false).InvokeAsync(new DeleteRepositoryRequest { RepositoryId = f.Serving.RepositoryId, ExpectedRevision = revision }, f.Authority);
            }
            await f.Serving.Forge.WaitForFeedAsync();
        }
    }

    [Fact]
    public async Task Cutover_between_search_and_hydration_keeps_the_recorded_build()
    {
        var captured = Capture();
        await using var f = await CreateAsync(captured);
        var originalRoute = (await f.PrepareAsync()).Repositories.Single(); var original = originalRoute.BuildId;
        f.First.OnLookup = f.Second.OnLookup = async (input, _) =>
        {
            await f.PublishReplacementAsync();
            await f.Serving.Forge.WaitForReadStateAsync();
            return LookupReply(input);
        };
        var result = await f.Serving.Forge.Search(false).InvokeAsync(new LookupCodeSymbolsRequest { Name = "Example" }, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(CodeReadStatus.Found, Assert.Single(result.Matches).Status);
        Assert.Equal(originalRoute.Revision, result.Matches[0].Source.Revision);
        Assert.Equal(EngineGuid.ToBytes(original!.Value), Assert.Single(f.First.HydrateRequests.Concat(f.Second.HydrateRequests)).Builds.Pins()[0].Build.BuildId);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    [Fact]
    public async Task Missing_search_pins_retry_once_and_uncertain_hydration_cannot_spend_twice()
    {
        var captured = Capture();
        await using var f = await CreateAsync(captured, new() { MaximumWorkUnits = 100 });
        var calls = 0;
        f.First.OnLookup = f.Second.OnLookup = (input, _) => Task.FromResult(Interlocked.Increment(ref calls) == 1
            ? new SymbolLookupResponse { MissingBuilds = new() } : LookupReply(input));
        var gateway = f.Serving.Forge.Search(false);
        var result = await gateway.InvokeAsync(new LookupCodeSymbolsRequest { Name = "Example" }, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(CodeSearchStatus.Complete, result.Status);
        var first = Assert.Single(f.First.LookupRequests);
        var second = Assert.Single(f.Second.LookupRequests);
        Assert.Equal(first.Builds, second.Builds);
        Assert.Equal(first.Scope, second.Scope);
        f.First.HydrateRequests.Clear();
        f.Second.HydrateRequests.Clear();
        f.First.OnHydrate = f.Second.OnHydrate = (_, _) => throw new RpcException(new(StatusCode.Unavailable, "Controlled hydration transport loss."));
        result = await gateway.InvokeAsync(new LookupCodeSymbolsRequest { Name = "Example" }, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(CodeSearchStatus.Partial, result.Status);
        Assert.Equal(CodeReadStatus.Unavailable, Assert.Single(result.Matches).Status);
        Assert.Equal(90ul, Assert.Single(f.First.HydrateRequests.Concat(f.Second.HydrateRequests)).Budget.MaxWorkUnits);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    [Fact]
    public async Task Symbol_search_results_take_their_preview_budget_from_the_symbol_option()
    {
        var captured = Capture();
        await using var f = await FixtureAsync(TestOperations.Register, captured);
        f.First.OnLookup = f.Second.OnLookup = (input, _) => Task.FromResult(LookupReply(input));
        f.First.OnHydrate = f.Second.OnHydrate = (input, _) => Task.FromResult(Hydrate(input));
        var gateway = f.Serving.Forge.Search(false);
        var sent = new List<(uint, string?)>();
        foreach (var symbolBytes in new int?[] { 0, null, 6 })
        {
            var page = (await gateway.InvokeAsync(new SearchCodeRequest { Query = "Example type:symbol",
                Options = new() { SnippetBytes = 4096, SymbolSnippetBytes = symbolBytes } }, f.Authority, TestContext.Current.CancellationToken)).Page;
            var hydrate = Assert.Single(f.First.HydrateRequests.Concat(f.Second.HydrateRequests));
            f.First.HydrateRequests.Clear(); f.Second.HydrateRequests.Clear();
            var symbol = Assert.IsType<CodeSymbolSearchResult>(Assert.Single(page.Results));
            Assert.Equal("csharp", symbol.Language);
            sent.Add((hydrate.SnippetBytes, symbol.Snippet));
        }
        Assert.Equal([(0u, ""), (4096u, "class"), (6u, "class")], sent);
        var invalid = new SearchCodeRequest { Query = "Example type:symbol", Options = new() { SymbolSnippetBytes = 16385 } };
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(invalid, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // A lookup the work limit stopped has used its allowance, so nothing is left to read its hits' details.
    [Fact]
    public async Task Partial_search_preserves_work_limit_without_fetching_unfunded_content()
    {
        var captured = Capture();
        await using var f = await CreateAsync(captured, new() { MaximumWorkUnits = 100 });
        f.First.OnLookup = f.Second.OnLookup = (input, _) =>
        {
            var result = LookupReply(input);
            result.Page.Execution.WorkUnits = input.Budget.MaxWorkUnits;
            result.Page.Execution.PartialReasons.Add(PartialReason.WorkLimit);
            return Task.FromResult(result);
        };
        var page = await f.Serving.Forge.Search(false).InvokeAsync(new LookupCodeSymbolsRequest { Name = "Example" }, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(CodeSearchStatus.Partial, page.Status);
        Assert.False(page.HasMore);
        Assert.Equal(CodeReadStatus.Unavailable, Assert.Single(page.Matches).Status);
        Assert.Contains(SearchPartialReason.WorkLimit, page.Execution!.PartialReasons);
        Assert.Empty(f.First.HydrateRequests.Concat(f.Second.HydrateRequests));
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // The lookup's engine deadline ends a response reserve before the operation's, so a lookup that stops at it returns its page, which
    // keeps its hit with its details, instead of the operation's deadline cancelling the call.
    [Fact]
    public async Task A_lookup_stopped_at_its_engine_deadline_returns_its_page()
    {
        var captured = Capture();
        await using var f = await CreateAsync(captured);
        f.First.OnLookup = f.Second.OnLookup = async (input, context) =>
        {
            await Task.Delay((int)input.Budget.DeadlineMs, context.CancellationToken);
            var result = LookupReply(input);
            result.Page.Execution.PartialReasons.Add(PartialReason.Deadline);
            return result;
        };
        var page = await f.Serving.Forge.Search(false).InvokeAsync(new LookupCodeSymbolsRequest { Name = "Example", Options = new() { DeadlineMilliseconds = 1000 } },
            f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(CodeSearchStatus.Partial, page.Status);
        Assert.Contains(SearchPartialReason.Deadline, page.Execution!.PartialReasons);
        // The stopped lookup costs the work it reports, so the rest of the allowance reads the hit's details.
        Assert.Equal(CodeReadStatus.Found, Assert.Single(page.Matches).Status);
        Assert.InRange(Assert.Single(f.First.LookupRequests.Concat(f.Second.LookupRequests)).Budget.DeadlineMs,
            1u, 1000u - (uint)EngineStepDeadline.MaximumResponseReserve.TotalMilliseconds);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // A name matcher or path regex the engine does not run fails the lookup and the type:symbol search as an invalid argument with
    // the search's message, without a failover or hydration.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task A_lookup_the_engine_does_not_run_is_an_invalid_argument(bool search)
    {
        var captured = Capture();
        await using var f = search ? await FixtureAsync(TestOperations.Register, captured) : await CreateAsync(captured);
        f.First.OnLookup = f.Second.OnLookup = (_, _) => Task.FromResult(new SymbolLookupResponse { InvalidQuery = new() { Reason = QueryError.InvalidRegex } });
        var gateway = f.Serving.Forge.Search(false);
        var error = await Assert.ThrowsAsync<OperationFailure>(() => search
            ? gateway.InvokeAsync(new SearchCodeRequest { Query = "Example type:symbol file:[" }, f.Authority, TestContext.Current.CancellationToken).AsTask()
            : gateway.InvokeAsync(new LookupCodeSymbolsRequest { Name = "Example" }, f.Authority, TestContext.Current.CancellationToken).AsTask());
        Assert.Equal((FailureCode.InvalidArgument, "The regular expression is not valid or is too complex."), (error.Code, error.Message));
        Assert.Single(f.First.LookupRequests.Concat(f.Second.LookupRequests));
        Assert.Empty(f.First.HydrateRequests.Concat(f.Second.HydrateRequests));
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    [Fact]
    public async Task Bounds_overload_and_cancellation_release_the_request_and_node_permits()
    {
        var captured = Capture();
        await using var f = await CreateAsync(captured, new() { ActiveRequests = 1, ActivePerTenant = 1, ActivePerActor = 1,
            QueuedRequests = 0, QueuedPerTenant = 0, QueuedPerActor = 0, ActivePerNode = 1 });
        var gateway = f.Serving.Forge.Search(false);
        var valid = new LookupCodeSymbolsRequest { Name = "Example" };
        foreach (var input in new[] { valid with { Name = "" }, valid with { Name = new string('é', 513) },
            valid with { Match = SymbolNameMatch.Regex, Name = new string('a', 257) }, valid with { Kind = (CodeSymbolKind)99 }, valid with { Kind = CodeSymbolKind.Impl },
            valid with { Options = new() { PageSize = 1001 } }, valid with { Options = new() { SnippetBytes = 16385 } },
            valid with { Options = new() { MaximumWorkUnits = 0 } }, valid with { Options = new() { SymbolSnippetBytes = 0 } } })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(input, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Empty(f.First.LookupRequests.Concat(f.Second.LookupRequests));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.First.OnHydrate = f.Second.OnHydrate = async (_, context) =>
        {
            entered.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, context.CancellationToken); return new(); }
            finally { exited.TrySetResult(); }
        };
        using var cancel = new CancellationTokenSource();
        var pending = gateway.InvokeAsync(valid, f.Authority, cancel.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(FailureCode.ResourceExhausted, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(valid, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await exited.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await Eventual.UntilAsync(() => Task.FromResult(captured.Messages.Any(x => x.Outcome == GatewayReadCompletedOutcome.Cancelled)), "cancelled lookup event");
        f.First.OnHydrate = f.Second.OnHydrate = (input, _) => Task.FromResult(Hydrate(input));
        Assert.Equal(CodeSearchStatus.Complete, (await gateway.InvokeAsync(valid, f.Authority, TestContext.Current.CancellationToken)).Status);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    [Fact]
    public async Task Invalid_hydration_cannot_change_ordinals_builds_or_work_accounting()
    {
        var captured = Capture();
        await using var f = await CreateAsync(captured);
        foreach (var fault in new[] { "ordinal", "build", "work", "count", "range", "unavailable_payload" })
        {
            f.First.OnHydrate = f.Second.OnHydrate = (input, _) =>
            {
                var output = Hydrate(input);
                switch (fault)
                {
                    case "ordinal": output.Matches[0].Symbol.Ordinal++; break;
                    case "build": output.Matches[0].Target.File.RepositoryId = 999; break;
                    case "work": output.Execution.WorkUnits = input.Budget.MaxWorkUnits + 1; break;
                    case "count": output.Matches.Clear(); break;
                    case "range": output.Matches[0].Symbol.Range.End++; break;
                    case "unavailable_payload": output.Matches[0].Status = ReadStatus.Unavailable; break;
                }
                return Task.FromResult(output);
            };
            Assert.Equal(FailureCode.Unavailable, (await Assert.ThrowsAsync<OperationFailure>(() => f.Serving.Forge.Search(false)
                .InvokeAsync(new LookupCodeSymbolsRequest { Name = "Example" }, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        }
        Assert.Equal(6, f.First.HydrateRequests.Count + f.Second.HydrateRequests.Count);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }
}
