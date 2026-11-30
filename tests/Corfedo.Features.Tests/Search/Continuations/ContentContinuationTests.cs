using Corfedo.Troupe.Testing;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Reads.Content;
using Corfedo.Features.Search.Symbols;
using Corfedo.Runtime.Security;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Corfedo.Testing.Hosting.Search.SearchWorld;
using static Corfedo.Testing.Application.Search.ReadEventsCapture;
using Corfedo.Features.Engine;

namespace Corfedo.Features.Tests.Search.Continuations;

[Trait("Category", "Integration")]
public sealed class ContentContinuationTests
{
    // Tree and symbol pages started on a build continue on it after a cutover while it is retained, with or without a revision, and report
    // its revision. After retention the next page is stale with the serving revision, no entries and no continuation, without engine work.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pages_continue_on_their_build_until_retention_ends(bool withRevision)
    {
        var captured = Capture(); await using var f = await Fixture(captured); var gateway = f.Serving.Forge.Search(false);
        var previous = (await f.PrepareAsync()).Repositories.Single(); var name = await f.RepositoryNameAsync();
        var revision = withRevision ? previous.Revision![..7] : null;
        var tree = new ListCodeTreeRequest { Repository = new() { Repository = name, Revision = revision }, Directory = "src", PageSize = 2 };
        var symbols = new ListCodeSymbolsRequest { File = new() { Repository = name, Path = "src/z.cs", Revision = revision }, PageSize = 2 };
        var firstTree = await gateway.InvokeAsync(tree, f.Authority, TestContext.Current.CancellationToken);
        var firstSymbols = await gateway.InvokeAsync(symbols, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal((previous.Revision, previous.Revision), (firstTree.Revision, firstSymbols.Revision));
        tree = tree with { Continuation = firstTree.Continuation }; symbols = symbols with { Continuation = firstSymbols.Continuation };

        f.Serving.Forge.Commit = new('b', 40); await f.PublishReplacementAsync();
        var current = (await f.PrepareAsync()).Repositories.Single(); Assert.NotEqual(previous.Revision, current.Revision);
        var nextTree = await gateway.InvokeAsync(tree, f.Authority, TestContext.Current.CancellationToken);
        var nextSymbols = await gateway.InvokeAsync(symbols, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal((CodeReadStatus.Found, previous.Revision), (nextTree.Status, nextTree.Revision)); Assert.Equal("src/zz.cs", Assert.Single(nextTree.Entries).Path);
        Assert.Equal((CodeReadStatus.Found, previous.Revision), (nextSymbols.Status, nextSymbols.Revision)); Assert.Equal(2, nextSymbols.Symbols.Count);
        Assert.All(f.First.TreeRequests.Concat(f.Second.TreeRequests), x => Assert.Equal(previous.BuildId, EngineGuid.FromBytes(x.Build.Build.BuildId)));
        Assert.All(f.First.SymbolRequests.Concat(f.Second.SymbolRequests), x => Assert.Equal(previous.BuildId, EngineGuid.FromBytes(x.File.Build.Build.BuildId)));

        await RetireAsync(f); var calls = Calls(f);
        var staleTree = await gateway.InvokeAsync(tree, f.Authority, TestContext.Current.CancellationToken);
        var staleSymbols = await gateway.InvokeAsync(symbols, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal((CodeReadStatus.Stale, null, current.Revision, null), (staleTree.Status, staleTree.Revision, staleTree.CurrentRevision, staleTree.Continuation));
        Assert.Equal((CodeReadStatus.Stale, null, current.Revision, null), (staleSymbols.Status, staleSymbols.Revision, staleSymbols.CurrentRevision, staleSymbols.Continuation));
        Assert.Empty(staleTree.Entries); Assert.Empty(staleSymbols.Symbols); Assert.Equal(calls, Calls(f));
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // An engine stale-cursor response on a continuation page is status stale with the serving revision, never an unavailable error.
    [Fact]
    public async Task Engine_stale_cursors_are_stale_pages()
    {
        var captured = Capture(); await using var f = await Fixture(captured); var gateway = f.Serving.Forge.Search(false);
        var route = (await f.PrepareAsync()).Repositories.Single(); var name = await f.RepositoryNameAsync();
        var tree = new ListCodeTreeRequest { Repository = new() { Repository = name }, Directory = "src", PageSize = 2 };
        var symbols = new ListCodeSymbolsRequest { File = new() { Repository = name, Path = "src/z.cs" }, PageSize = 2 };
        tree = tree with { Continuation = (await gateway.InvokeAsync(tree, f.Authority, TestContext.Current.CancellationToken)).Continuation };
        symbols = symbols with { Continuation = (await gateway.InvokeAsync(symbols, f.Authority, TestContext.Current.CancellationToken)).Continuation };
        var rejected = new RpcException(new Status(StatusCode.FailedPrecondition, "The cursor does not belong to this build."));
        f.First.OnListTree = f.Second.OnListTree = (_, _) => Task.FromException<ListTreeResponse>(rejected);
        f.First.OnListSymbols = f.Second.OnListSymbols = (_, _) => Task.FromException<ListSymbolsResponse>(rejected);
        var staleTree = await gateway.InvokeAsync(tree, f.Authority, TestContext.Current.CancellationToken);
        var staleSymbols = await gateway.InvokeAsync(symbols, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal((CodeReadStatus.Stale, route.Revision, null), (staleTree.Status, staleTree.CurrentRevision, staleTree.Continuation)); Assert.Empty(staleTree.Entries);
        Assert.Equal((CodeReadStatus.Stale, route.Revision, null), (staleSymbols.Status, staleSymbols.CurrentRevision, staleSymbols.Continuation)); Assert.Empty(staleSymbols.Symbols);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // A continuation on the retained build expires after the token lifetime, not at the build's RetainUntil: after retention the page is
    // stale, not continuation_expired.
    [Fact]
    public async Task Token_expiry_is_the_lifetime_not_the_retention()
    {
        var captured = Capture(); await using var f = await Fixture(captured); var gateway = f.Serving.Forge.Search(false);
        var previous = (await f.PrepareAsync()).Repositories.Single();
        f.Serving.Forge.Commit = new('b', 40); await f.PublishReplacementAsync();
        await using (var db = f.Serving.Forge.Identity.TenantDb())
            await db.RepositoryPublications.ExecuteUpdateAsync(u => u.SetProperty(x => x.RetainUntil, DateTimeOffset.UtcNow.AddSeconds(30)), cancellationToken: TestContext.Current.CancellationToken);
        var tree = new ListCodeTreeRequest { Repository = new() { Repository = await f.RepositoryNameAsync(), Revision = previous.Revision }, Directory = "src", PageSize = 2 };
        var page = await gateway.InvokeAsync(tree, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(previous.Revision, page.Revision); var token = page.Continuation!;
        var decoded = Decode(f, token);
        Assert.Equal(TimeSpan.FromSeconds(GatewayContinuationTokens.LifetimeSeconds), decoded.ExpiresAt - decoded.IssuedAt);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    private static async Task RetireAsync(CallFixture f)
    {
        await using (var db = f.Serving.Forge.Identity.TenantDb())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
            await db.RepositoryPublications.ExecuteUpdateAsync(u => u.SetProperty(x => x.RetainUntil, DateTimeOffset.UtcNow.AddSeconds(-1)), cancellationToken: TestContext.Current.CancellationToken);
            (await db.TenantRoutingStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++;
            await db.SaveAuthorityAsync(); await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }
        await f.Serving.Forge.WaitForReadStateAsync();
    }
    private static async Task<CallFixture> Fixture(ReadEvents captured)
    {
        var f = await CallFixture.CreateAsync(TestOperations.Register, null, builder =>
        {
            builder.ReplaceForTest<ListCodeTreeHandler>(ProfileHost.Owner, ServiceDescriptor.Scoped(provider => ActivatorUtilities.CreateInstance<ListCodeTreeHandler>(provider, captured.Events(provider))));
            builder.ReplaceForTest<ListCodeSymbolsHandler>(ProfileHost.Owner, ServiceDescriptor.Scoped(provider => ActivatorUtilities.CreateInstance<ListCodeSymbolsHandler>(provider, captured.Events(provider))));
        });
        f.First.OnListTree = f.Second.OnListTree = (input, _) => Task.FromResult(TreePage(input));
        f.First.OnListSymbols = f.Second.OnListSymbols = (input, _) => Task.FromResult(SymbolPage(input));
        return f;
    }
    private static int Calls(CallFixture f) => f.First.TreeRequests.Count + f.Second.TreeRequests.Count + f.First.SymbolRequests.Count + f.Second.SymbolRequests.Count;
    // Controlled cursor bytes exercise opaque transport only; the fixture does not implement Rust's cursor formats.
    private static ListTreeResponse TreePage(ListTreeRequest input)
    {
        var result = new ListTreeResponse { Status = ReadStatus.Found, Execution = new() { WorkUnits = 10 } };
        if (input.HasContinuation) result.Entries.Add(new TreeEntry { Path = input.Directory + "/zz.cs", SizeBytes = 9 });
        else
        {
            result.Entries.Add(new TreeEntry { Path = input.Directory + "/module", Directory = true });
            result.Entries.Add(new TreeEntry { Path = input.Directory + "/z.cs", SizeBytes = 10 });
            result.Continuation = ByteString.CopyFromUtf8("next");
        }
        return result;
    }
    private static ListSymbolsResponse SymbolPage(ListSymbolsRequest input)
    {
        var start = input.HasContinuation ? (uint)input.Continuation[0] : 0u;
        return new() { Status = ReadStatus.Found, Execution = new() { WorkUnits = 10 }, Continuation = ByteString.CopyFrom([(byte)(start + 2)]),
            Symbols = { new SymbolRecord { Ordinal = start, Name = "Class", Kind = SymbolKind.Class, Range = new() { Start = 0, End = 10 }, StartLine = 1, EndLine = 3 },
                new SymbolRecord { Ordinal = start + 1, Name = "Method", Kind = SymbolKind.Method, Range = new() { Start = 3, End = 8 }, ParentOrdinal = start, StartLine = 2, EndLine = 2 } } };
    }
}
