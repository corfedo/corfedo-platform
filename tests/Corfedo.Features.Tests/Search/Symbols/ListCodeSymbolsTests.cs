using Corfedo.Troupe.Testing;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Data.Entities.Identity;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.History;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.Symbols;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Corfedo.Testing.Hosting.Search.SearchWorld;
using static Corfedo.Testing.Application.Search.ReadEventsCapture;
using Corfedo.Contracts.Repositories;
using Corfedo.Features.Engine;

namespace Corfedo.Features.Tests.Search.Symbols;

[Trait("Category", "Integration")]
public sealed class ListCodeSymbolsTests
{
    // Complete 1000-symbol pages cross both transports intact, including names expanded by JSON escaping.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Maximum_page_and_escaped_output_bounds_are_enforced(bool remote)
    {
        var captured = Capture(); await using var f = await Fixture(captured); var file = await Address(f); var escaped = false;
        f.First.OnListSymbols = f.Second.OnListSymbols = (_, _) => Task.FromResult(new ListSymbolsResponse
        {
            Status = ReadStatus.Found, Execution = new() { WorkUnits = 1000 },
            Symbols = { Enumerable.Range(0, 1000).Select(i => new SymbolRecord { Ordinal = (uint)i, Name = escaped ? new string('\u0001', 500) : "Symbol" + i,
                Kind = SymbolKind.Function, Range = new() { Start = (ulong)i, End = (ulong)i + 1 }, StartLine = 1, EndLine = 1 }) }
        });
        var gateway = f.Serving.Forge.Search(remote); var request = new ListCodeSymbolsRequest { File = file, PageSize = 1000 };
        Assert.Equal(1000, (await gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken)).Symbols.Count);
        escaped = true;
        Assert.Equal(1000, (await gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken)).Symbols.Count);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // The Gateway resolves the address to the serving build, preserve file-local symbol identity, byte and one-based line geometry
    // and use zero database commands, with no connection during engine work.
    // Replays keep the parent immutable, retain absolute expiry and emit one content-free event per page; symbols never enter search history.
    // Every engine kind, impl blocks included, is the code symbol kind of the same name.
    [Fact]
    public void Engine_symbol_kinds_map_by_name()
    {
        foreach (var kind in Enum.GetValues<SymbolKind>().Where(x => x != SymbolKind.Unspecified))
            Assert.Equal(kind.ToString(), ListCodeSymbolsHandler.Symbol(new SymbolRecord { Name = "x", Kind = kind, Range = new() }).Kind.ToString());
        Assert.Equal(Enum.GetValues<SymbolKind>().Length - 1, Enum.GetValues<CodeSymbolKind>().Length);
    }

    [Fact]
    public async Task Warm_pages_and_parallel_replay_keep_exact_file_and_immutable_progress()
    {
        var captured = Capture(); await using var f = await Fixture(captured, new() { MaximumPageSize = 2 }, observeSessions: true);
        var file = await Address(f); var route = (await f.PrepareAsync()).Repositories.Single(); await WarmAsync(f); var open = -1;
        f.First.OnListSymbols = f.Second.OnListSymbols = async (input, context) =>
        { open = await f.Serving.Forge.Observation.Probe.OpenConnectionsAsync(context.CancellationToken); return Page(input); };
        var gateway = f.Serving.Forge.Search(false); var request = new ListCodeSymbolsRequest { File = file, PageSize = 100 };
        f.Commands.Reset(); var first = await gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken);
        AssertWarm(f); Assert.Equal(0, open); Assert.NotNull(first.Continuation);
        Assert.Equal((file.Repository, file.Path, route.Revision), (first.Repository, first.Path, first.Revision)); Assert.Null(first.CurrentRevision);
        Assert.Equal([0u, 1u], first.Symbols.Select(x => x.Id)); Assert.Equal(CodeSymbolKind.Class, first.Symbols[0].Kind);
        Assert.Equal(new CodeByteRange { Start = 3, End = 8 }, first.Symbols[1].Bytes); Assert.Equal(0u, first.Symbols[1].ParentId);
        Assert.Equal(new CodeLineRange { Start = 1, End = 3 }, first.Symbols[0].Lines); Assert.Equal(new CodeLineRange { Start = 2, End = 2 }, first.Symbols[1].Lines);
        var sent = Assert.Single(f.First.SymbolRequests.Concat(f.Second.SymbolRequests)); Assert.Equal(2u, sent.PageSize);
        Assert.Equal(file.Path, sent.File.Path); Assert.Equal(EngineGuid.ToBytes(route.BuildId!.Value), sent.File.Build.Build.BuildId);
        var expiry = Decode(f, first.Continuation!).ExpiresAt;
        Assert.Empty(sent.Continuation);
        var nextRequest = request with { Continuation = first.Continuation };
        f.Commands.Reset(); var next = await gateway.InvokeAsync(nextRequest, f.Authority with { Provenance = f.Authority.Provenance with { UserAgent = "next page" } }, TestContext.Current.CancellationToken);
        AssertWarm(f); Assert.Equal([2u, 3u], next.Symbols.Select(x => x.Id)); Assert.NotNull(next.Continuation);
        var replays = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => gateway.InvokeAsync(nextRequest, f.Authority).AsTask()));
        Assert.All(replays, page => Assert.Equal(next.Symbols, page.Symbols));
        Assert.Equal(expiry, Decode(f, next.Continuation!).ExpiresAt);
        Assert.All(replays, page => Assert.Equal(next.Continuation, page.Continuation));
        var events = captured.Messages.ToArray(); Assert.Equal(4, events.Length);
        Assert.All(events, e => { Assert.Equal(GatewayReadCompletedKind.FileSymbols, e.Kind); Assert.False(e.RecordsHistory); Assert.Null(e.Search); });
        Assert.True(events[0].FirstPage); Assert.False(events[1].FirstPage); Assert.Equal("next page", events[1].Provenance.UserAgent);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
        await using var check = f.Serving.Forge.Identity.TenantDb(); Assert.Empty(await check.SearchHistoryEntries.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // Path, revision and page-size changes and using a symbol token for search fail before another engine call; absolute expiry is a typed error.
    [Fact]
    public async Task Continuation_binds_operation_and_file_intent_and_expires()
    {
        var captured = Capture(); await using var f = await Fixture(captured); var file = await Address(f); var gateway = f.Serving.Forge.Search(false);
        var request = new ListCodeSymbolsRequest { File = file, PageSize = 2 };
        var first = await gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken); request = request with { Continuation = first.Continuation };
        foreach (var changed in new[] { request with { File = file with { Path = "src/other.cs" } }, request with { File = file with { Revision = first.Revision } },
            request with { PageSize = 3 } })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(changed, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new SearchCodeRequest()
            { Query = "query", Continuation = first.Continuation }, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Equal(1, Calls(f)); Assert.Empty(f.First.Requests); Assert.Empty(f.Second.Requests);
        request = request with { Continuation = Expire(f, request.Continuation!) };
        Assert.Equal(FailureCode.ContinuationExpired, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Equal(1, Calls(f)); await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // Symbol paging never uses frozen search membership to bypass current access: actor, permission and deletion fences deny before or after engine execution without releasing protected results.
    // A repository that is no longer authorized before the page resolves is indistinguishable from an unknown one.
    [Theory]
    [InlineData("actor", false)] [InlineData("actor", true)]
    [InlineData("permission", false)] [InlineData("permission", true)]
    [InlineData("deletion", false)] [InlineData("deletion", true)]
    public async Task Revocation_denies_strict_continuations(string fence, bool duringCall)
    {
        var captured = Capture(); await using var f = await Fixture(captured); var file = await Address(f); var gateway = f.Serving.Forge.Search(false);
        var request = new ListCodeSymbolsRequest { File = file, PageSize = 2 };
        var first = await gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken);
        if (duringCall) f.First.OnListSymbols = f.Second.OnListSymbols = async (input, _) => { await Revoke(); return Page(input); };
        else await Revoke();
        Assert.Equal(duringCall || fence == "actor" ? FailureCode.PermissionDenied : FailureCode.RepositoryNotFound, (await Assert.ThrowsAsync<OperationFailure>(() =>
            gateway.InvokeAsync(request with { Continuation = first.Continuation }, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Equal(duringCall ? 2 : 1, Calls(f));

        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);

        async Task Revoke()
        {
            if (fence == "actor")
            {
                await using var db = f.Serving.Forge.Identity.SystemDb(); (await db.Actors.SingleAsync(x => x.ActorId == f.Authority.ActorId)).State = Corfedo.Data.Entities.Identity.ActorState.Disabled;
                await db.SaveAuthorityAsync();
            }
            else if (fence == "permission")
            {
                await using var db = f.Serving.Forge.Identity.TenantDb(); await using var transaction = await db.Database.BeginTransactionAsync();
                (await db.Memberships.SingleAsync(x => x.ActorId == f.Authority.ActorId)).Role = MembershipRole.Member;
                (await db.TenantAccessStates.SingleAsync()).Revision++; await db.SaveAuthorityAsync(); await transaction.CommitAsync();
            }
            else
            {
                long revision; await using (var db = f.Serving.Forge.Identity.TenantDb()) revision = (await db.Repositories.SingleAsync()).Revision;
                await f.Serving.Forge.Gateway(false).InvokeAsync(new DeleteRepositoryRequest { RepositoryId = f.Serving.RepositoryId, ExpectedRevision = revision }, f.Authority);
            }
            await f.Serving.Forge.WaitForFeedAsync();
        }
    }

    // An uncertain full-share primary leaves no work for failover and preserves the exact cursor and file.
    // A budget-cut response remains visibly partial without creating a cursor or an exhausted-page claim.
    [Fact]
    public async Task Full_primary_budget_prevents_unfunded_retry_and_partial_page_stops()
    {
        var captured = Capture(); await using var f = await Fixture(captured, new() { MaximumWorkUnits = 100 }); var file = await Address(f);
        var gateway = f.Serving.Forge.Search(false); var request = new ListCodeSymbolsRequest { File = file, PageSize = 2, MaximumWorkUnits = 1000 };
        var first = await gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken); f.First.SymbolRequests.Clear(); f.Second.SymbolRequests.Clear(); var calls = 0;
        f.First.OnListSymbols = f.Second.OnListSymbols = (input, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1) throw new RpcException(new(StatusCode.Unavailable, "Controlled symbol transport loss."));
            var page = Page(input); page.ClearContinuation(); page.Execution.PartialReasons.Add(PartialReason.WorkLimit); return Task.FromResult(page);
        };
        var result = await gateway.InvokeAsync(request with { Continuation = first.Continuation }, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(CodeReadStatus.Unavailable, result.Status);
        Assert.Null(result.Continuation);
        var sent = Assert.Single(f.First.SymbolRequests.Concat(f.Second.SymbolRequests));
        Assert.Equal(new byte[] { 2 }, sent.Continuation.ToByteArray());
        Assert.Equal(100ul, sent.Budget.MaxWorkUnits);
        var partial = await gateway.InvokeAsync(request with { Continuation = first.Continuation }, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(CodeReadStatus.Found, partial.Status);
        Assert.Null(partial.Continuation);
        Assert.Equal([SearchPartialReason.WorkLimit], partial.Execution!.PartialReasons);

        Assert.Equal(GatewayReadCompletedOutcome.Partial, captured.Messages.Last().Outcome); await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // An unknown repository fails and an unknown revision is stale with the serving revision, both without engine work and never
    // reading another build; malformed engine pages, excessive work and cursor-on-partial responses fail without retry or persistence.
    [Fact]
    public async Task Unresolved_addresses_and_invalid_engine_pages_never_deliver_or_store_progress()
    {
        var captured = Capture(); await using var f = await Fixture(captured); var file = await Address(f); var gateway = f.Serving.Forge.Search(false);
        var serving = (await f.PrepareAsync()).Repositories.Single().Revision;
        Assert.Equal(FailureCode.RepositoryNotFound, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new ListCodeSymbolsRequest { File = file with { Repository = "example.test/missing" } },
            f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        var stale = await gateway.InvokeAsync(new ListCodeSymbolsRequest { File = file with { Revision = "0000000" } }, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal((CodeReadStatus.Stale, null, serving), (stale.Status, stale.Revision, stale.CurrentRevision));
        Assert.Empty(stale.Symbols); Assert.Null(stale.Continuation);
        Assert.Equal(0, Calls(f));
        foreach (var fault in new[] { "order", "range", "work", "partial_cursor", "cursor_size", "status" })
        {
            f.First.OnListSymbols = f.Second.OnListSymbols = (input, _) =>
            {
                var page = Page(input);
                switch (fault)
                {
                    case "order": page.Symbols[1].Ordinal = page.Symbols[0].Ordinal; break;
                    case "range": page.Symbols[0].Range.Start = 99; break;
                    case "work": page.Execution.WorkUnits = input.Budget.MaxWorkUnits + 1; break;
                    case "partial_cursor": page.Execution.PartialReasons.Add(PartialReason.WorkLimit); break;
                    case "cursor_size": page.Continuation = ByteString.CopyFrom(new byte[4097]); break;
                    case "status": page.Status = ReadStatus.NotFound; break;
                }
                return Task.FromResult(page);
            };
            Assert.Equal(FailureCode.Unavailable, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new ListCodeSymbolsRequest { File = file, PageSize = 2 }, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        }
        Assert.Equal(6, Calls(f)); await using (var db = f.Serving.Forge.Identity.TenantDb())
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // Invalid page and budget limits fail before SQL/engine work. Cancellation reaches the RPC and frees actor/node admission for the next bounded page.
    [Fact]
    public async Task Bounds_and_cancellation_release_admission()
    {
        var captured = Capture(); await using var f = await Fixture(captured); var file = await Address(f); var gateway = f.Serving.Forge.Search(false); f.Commands.Reset();
        foreach (var input in new ListCodeSymbolsRequest[] { new() { File = file, PageSize = 0 }, new() { File = file, PageSize = 1001 },
            new() { File = file, MaximumWorkUnits = 0 }, new() { File = file, DeadlineMilliseconds = 60001 } })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(input, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Empty(f.Commands.Commands); Assert.Equal(0, Calls(f));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.First.OnListSymbols = f.Second.OnListSymbols = async (_, context) =>
        { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, context.CancellationToken); return new(); };
        using var cancel = new CancellationTokenSource(); var pending = gateway.InvokeAsync(new ListCodeSymbolsRequest { File = file }, f.Authority, cancel.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Corfedo.Testing.Processes.Eventual.UntilAsync(() => Task.FromResult(captured.Messages.Count == 5), "cancelled symbol event");
        f.First.OnListSymbols = f.Second.OnListSymbols = (input, _) => Task.FromResult(Page(input));
        Assert.Equal(CodeReadStatus.Found, (await gateway.InvokeAsync(new ListCodeSymbolsRequest { File = file }, f.Authority, TestContext.Current.CancellationToken)).Status);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    private static async Task<CallFixture> Fixture(ReadEvents captured, ReadExecutionOptions? limits = null, bool observeSessions = false)
    {
        var f = await CallFixture.CreateAsync(TestOperations.Register, limits is null ? null : ProfileHost.Values(limits), builder =>
        {
            builder.ReplaceForTest<ListCodeSymbolsHandler>(ProfileHost.Owner, ServiceDescriptor.Scoped(provider => ActivatorUtilities.CreateInstance<ListCodeSymbolsHandler>(provider, captured.Events(provider))));
            builder.ReplaceForTest<SearchFlow>(ProfileHost.Owner, ServiceDescriptor.Scoped(provider => ActivatorUtilities.CreateInstance<SearchFlow>(provider, captured.Events(provider))));
        }, observeSessions: observeSessions);
        f.First.OnListSymbols = f.Second.OnListSymbols = (input, _) => Task.FromResult(Page(input)); return f;
    }
    private static int Calls(CallFixture f) => f.First.SymbolRequests.Count + f.Second.SymbolRequests.Count;
    private static async Task<CodeFileAddress> Address(CallFixture f) => new() { Repository = await f.RepositoryNameAsync(), Path = "src/code.cs" };
    // The cursor bytes are controlled fixture data, not an implementation of the Rust cursor format.
    private static ListSymbolsResponse Page(ListSymbolsRequest input)
    {
        var start = input.HasContinuation ? (uint)input.Continuation[0] : 0u;
        return new() { Status = ReadStatus.Found, Execution = new() { WorkUnits = 10 }, Continuation = ByteString.CopyFrom([(byte)(start + 2)]),
            Symbols = { new SymbolRecord { Ordinal = start, Name = "Class", Kind = SymbolKind.Class, Range = new() { Start = 0, End = 10 }, StartLine = 1, EndLine = 3 },
                new SymbolRecord { Ordinal = start + 1, Name = "Method", Kind = SymbolKind.Method, Range = new() { Start = 3, End = 8 }, ParentOrdinal = start, StartLine = 2, EndLine = 2 } } };
    }
}
