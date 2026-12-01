using Corfedo.Troupe.Testing;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Data.Entities.Identity;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.History;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.Reads.Content;
using Corfedo.Features.Search.Symbols;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Corfedo.Testing.Hosting.Search.SearchWorld;
using static Corfedo.Testing.Application.Search.ReadEventsCapture;
using Corfedo.Contracts.Repositories;
using Corfedo.Features.Engine;

namespace Corfedo.Features.Tests.Search.Reads.Content;

[Trait("Category", "Integration")]
public sealed class ListCodeTreeTests
{
    // The Gateway resolves the repository to its serving build, return child paths and use zero database commands with no product connection during execution.
    // Replayed directory tokens return identical results without advancing stored state, and tree events never record history or paths.
    [Fact]
    public async Task Warm_directory_pages_and_replay_keep_the_resolved_build()
    {
        var captured = Capture(); await using var f = await Fixture(captured, new() { MaximumPageSize = 2 }, observeSessions: true); var repository = await Address(f);
        var route = (await f.PrepareAsync()).Repositories.Single(); await WarmAsync(f); var open = -1;
        f.First.OnListTree = f.Second.OnListTree = async (input, context) =>
        { open = await f.Serving.Forge.Observation.Probe.OpenConnectionsAsync(context.CancellationToken); return Page(input); };
        var gateway = f.Serving.Forge.Search(false); var request = new ListCodeTreeRequest { Repository = repository, Directory = "src", PageSize = 100 };
        f.Commands.Reset(); var first = await gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken);
        AssertWarm(f); Assert.Equal(0, open); Assert.NotNull(first.Continuation);
        Assert.Equal((repository.Repository, route.Revision), (first.Repository, first.Revision)); Assert.Null(first.CurrentRevision);
        Assert.Equal(["src/module", "src/z.cs"], first.Entries.Select(x => x.Path)); Assert.True(first.Entries[0].Directory);
        Assert.Equal(0ul, first.Entries[0].SizeBytes); Assert.Equal(10ul, first.Entries[1].SizeBytes);
        var wire = Assert.Single(f.First.TreeRequests.Concat(f.Second.TreeRequests)); Assert.Equal(2u, wire.PageSize);
        Assert.Equal((ulong)f.Serving.RepositoryId, wire.Build.RepositoryId); Assert.Equal(route.BuildId, EngineGuid.FromBytes(wire.Build.Build.BuildId));
        var resumed = request with { Continuation = first.Continuation }; f.Commands.Reset();
        var next = await gateway.InvokeAsync(resumed, f.Authority, TestContext.Current.CancellationToken); AssertWarm(f); Assert.Equal("src/zz.cs", Assert.Single(next.Entries).Path); Assert.Null(next.Continuation);
        var copies = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => gateway.InvokeAsync(resumed, f.Authority).AsTask()));
        Assert.All(copies, x => Assert.Equal(next.Entries, x.Entries));
        Assert.All(f.First.TreeRequests.Concat(f.Second.TreeRequests), x => Assert.Equal(wire.Build, x.Build));
        Assert.Equal(4, captured.Messages.Count);
        Assert.All(captured.Messages, x => { Assert.Equal(GatewayReadCompletedKind.DirectoryTree, x.Kind); Assert.Null(x.Search); Assert.False(x.RecordsHistory); });
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // A directory token cannot change directory, revision, page size or operation; expiry returns continuation_expired without another engine call.
    [Fact]
    public async Task Directory_intent_and_expiry_are_bound_to_the_token()
    {
        var captured = Capture(); await using var f = await Fixture(captured); var repository = await Address(f); var gateway = f.Serving.Forge.Search(false);
        var request = new ListCodeTreeRequest { Repository = repository, Directory = "src", PageSize = 2 };
        var page = await gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken); request = request with { Continuation = page.Continuation };
        foreach (var changed in new[] { request with { Directory = "other" }, request with { Repository = repository with { Revision = page.Revision } }, request with { PageSize = 3 } })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(changed, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new ListCodeSymbolsRequest()
            { File = new() { Repository = repository.Repository, Path = "src/z.cs" }, Continuation = page.Continuation }, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Equal(1, Calls(f)); Assert.Empty(f.First.SymbolRequests); Assert.Empty(f.Second.SymbolRequests);
        request = request with { Continuation = Expire(f, request.Continuation!) };
        Assert.Equal(FailureCode.ContinuationExpired, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Equal(1, Calls(f)); await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // Directory validation uses the engine's repository path rule and exact identity; invalid paths fail before SQL/RPC while the empty root,
    // 4096-byte directories and names with ':' or '\' are valid.
    // UTF-8 tree ordering is preserved for BMP/supplementary names, whose UTF-16 ordinal order would be different.
    [Fact]
    public async Task Path_bounds_and_unicode_order_match_the_engine_contract()
    {
        var captured = Capture(); await using var f = await Fixture(captured); var repository = await Address(f); var gateway = f.Serving.Forge.Search(false); f.Commands.Reset();
        foreach (var path in new[] { "/src", "src/", "a//b", "a/../b", ".", "a\nb", "Icon\r", new string('é', 2049), "\ud800" })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new ListCodeTreeRequest { Repository = repository, Directory = path }, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        foreach (var size in new[] { 0, 1001 })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new ListCodeTreeRequest { Repository = repository, PageSize = size }, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Empty(f.Commands.Commands); Assert.Equal(0, Calls(f));
        f.First.OnListTree = f.Second.OnListTree = (_, _) => Task.FromResult(new ListTreeResponse { Status = ReadStatus.Found, Execution = new() });
        foreach (var directory in new[] { new string('é', 2048), "snapshots/a: b", "a\\b" })
            Assert.Equal(CodeReadStatus.Found, (await gateway.InvokeAsync(new ListCodeTreeRequest { Repository = repository, Directory = directory }, f.Authority, TestContext.Current.CancellationToken)).Status);
        f.First.OnListTree = f.Second.OnListTree = (_, _) => Task.FromResult(new ListTreeResponse { Status = ReadStatus.Found, Execution = new(),
            Entries = { new TreeEntry { Path = "\ue000", Directory = true }, new TreeEntry { Path = "\U00010000", Directory = true } } });
        var result = await gateway.InvokeAsync(new ListCodeTreeRequest { Repository = repository }, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(["\ue000", "\U00010000"], result.Entries.Select(x => x.Path)); await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // Malformed child paths, duplicate order and directory metadata are rejected without retry or checkpoint creation; an unknown
    // revision is stale with the serving revision and never selects another build.
    [Fact]
    public async Task Engine_pages_must_contain_only_immediate_children()
    {
        var captured = Capture(); await using var f = await Fixture(captured); var repository = await Address(f); var gateway = f.Serving.Forge.Search(false);
        var stale = await gateway.InvokeAsync(new ListCodeTreeRequest { Repository = repository with { Revision = "0000000" } }, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal((CodeReadStatus.Stale, null, (await f.PrepareAsync()).Repositories.Single().Revision), (stale.Status, stale.Revision, stale.CurrentRevision));
        Assert.Equal(0, Calls(f));
        foreach (var fault in new[] { "prefix", "descendant", "order", "files_first", "file_order", "directory", "size", "work", "partial_cursor", "cursor_size" })
        {
            f.First.OnListTree = f.Second.OnListTree = (input, _) =>
            {
                var page = Page(input);
                switch (fault)
                {
                    case "prefix": page.Entries[0].Path = "other/module"; break;
                    case "descendant": page.Entries[0].Path = "src/module/child"; break;
                    case "order": page.Entries[1].Path = page.Entries[0].Path; break;
                    case "files_first": page.Entries.Add(new TreeEntry { Path = "src/other", Directory = true }); break;
                    case "file_order": page.Entries.Add(new TreeEntry { Path = "src/a.cs", SizeBytes = 1 }); break;
                    case "directory": page.Entries[0].SizeBytes = 1; break;
                    case "size": page.Entries[1].SizeBytes = 32UL * 1024 * 1024 + 1; break;
                    case "work": page.Execution.WorkUnits = input.Budget.MaxWorkUnits + 1; break;
                    case "partial_cursor": page.Execution.PartialReasons.Add(PartialReason.WorkLimit); break;
                    case "cursor_size": page.Continuation = ByteString.CopyFrom(new byte[4097]); break;
                }
                return Task.FromResult(page);
            };
            Assert.Equal(FailureCode.Unavailable, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new ListCodeTreeRequest { Repository = repository, Directory = "src" }, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        }
        Assert.Equal(10, Calls(f));
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // Revoking the actor/repository or deleting the repository during a tree page denies all entries and creates no continuation despite a successful engine response.
    [Theory]
    [InlineData("actor")]
    [InlineData("permission")]
    [InlineData("deletion")]
    public async Task Current_access_fences_all_tree_entries(string fence)
    {
        var captured = Capture(); await using var f = await Fixture(captured); var repository = await Address(f);
        f.First.OnListTree = f.Second.OnListTree = async (input, _) =>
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
            return Page(input);
        };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => f.Serving.Forge.Search(false)
            .InvokeAsync(new ListCodeTreeRequest { Repository = repository }, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Equal(1, Calls(f));
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // A full-share uncertain primary cannot retry; partial execution stays explicit and cancellation releases request/node permits.
    [Fact]
    public async Task Full_primary_budget_partial_results_and_cancellation_remain_bounded()
    {
        var captured = Capture(); await using var f = await Fixture(captured, new() { MaximumWorkUnits = 100 }); var repository = await Address(f);
        var gateway = f.Serving.Forge.Search(false); var request = new ListCodeTreeRequest { Repository = repository, PageSize = 2, MaximumWorkUnits = 1000 };
        var first = await gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken); f.First.TreeRequests.Clear(); f.Second.TreeRequests.Clear(); var count = 0;
        f.First.OnListTree = f.Second.OnListTree = (input, _) =>
        {
            if (Interlocked.Increment(ref count) == 1) throw new RpcException(new(StatusCode.Unavailable, "Controlled tree transport loss."));
            var page = Page(input); page.ClearContinuation(); page.Execution.PartialReasons.Add(PartialReason.WorkLimit); return Task.FromResult(page);
        };
        var result = await gateway.InvokeAsync(request with { Continuation = first.Continuation }, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(CodeReadStatus.Unavailable, result.Status);
        Assert.Null(result.Continuation);
        var sent = Assert.Single(f.First.TreeRequests.Concat(f.Second.TreeRequests));
        Assert.Equal(100ul, sent.Budget.MaxWorkUnits);
        Assert.Equal((ulong)f.Serving.RepositoryId, sent.Build.RepositoryId);
        var partial = await gateway.InvokeAsync(request with { Continuation = first.Continuation }, f.Authority, TestContext.Current.CancellationToken);
        Assert.Null(partial.Continuation);
        Assert.Equal([SearchPartialReason.WorkLimit], partial.Execution!.PartialReasons);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.First.OnListTree = f.Second.OnListTree = async (_, context) => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, context.CancellationToken); return new(); };
        using var cancel = new CancellationTokenSource(); var pending = gateway.InvokeAsync(request, f.Authority, cancel.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Corfedo.Testing.Processes.Eventual.UntilAsync(() => Task.FromResult(captured.Messages.Count == 4), "cancelled tree event");
        f.First.OnListTree = f.Second.OnListTree = (input, _) => Task.FromResult(Page(input));
        Assert.Equal(CodeReadStatus.Found, (await gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken)).Status); await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // The declared 1000-entry bound crosses both transports intact, including paths expanded by JSON escaping.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Maximum_tree_page_preserves_all_entries(bool remote)
    {
        var captured = Capture(); await using var f = await Fixture(captured); var repository = await Address(f); var escaped = false;
        f.First.OnListTree = f.Second.OnListTree = (input, _) => Task.FromResult(new ListTreeResponse { Status = ReadStatus.Found, Execution = new() { WorkUnits = 1000 },
            Entries = { Enumerable.Range(0, 1000).Select(i => new TreeEntry { Path = (escaped ? new string('漢', 400) : "file") + $"-{i:D4}", SizeBytes = 10 }) } });
        var page = await f.Serving.Forge.Search(remote).InvokeAsync(new ListCodeTreeRequest { Repository = repository, PageSize = 1000 }, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(1000, page.Entries.Count); Assert.All(page.Entries, x => Assert.Equal(10ul, x.SizeBytes));
        escaped = true;
        var escapedPage = await f.Serving.Forge.Search(remote).InvokeAsync(new ListCodeTreeRequest { Repository = repository, PageSize = 1000 }, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(1000, escapedPage.Entries.Count);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    private static async Task<CallFixture> Fixture(ReadEvents captured, ReadExecutionOptions? limits = null, bool observeSessions = false)
    {
        var f = await CallFixture.CreateAsync(TestOperations.Register, limits is null ? null : ProfileHost.Values(limits), builder =>
        {
            builder.ReplaceForTest<ListCodeTreeHandler>(ProfileHost.Owner, ServiceDescriptor.Scoped(provider => ActivatorUtilities.CreateInstance<ListCodeTreeHandler>(provider, captured.Events(provider))));
            builder.ReplaceForTest<ListCodeSymbolsHandler>(ProfileHost.Owner, ServiceDescriptor.Scoped(provider => ActivatorUtilities.CreateInstance<ListCodeSymbolsHandler>(provider, captured.Events(provider))));
        }, observeSessions: observeSessions);
        f.First.OnListTree = f.Second.OnListTree = (input, _) => Task.FromResult(Page(input)); return f;
    }
    private static int Calls(CallFixture f) => f.First.TreeRequests.Count + f.Second.TreeRequests.Count;
    private static async Task<CodeRepositoryAddress> Address(CallFixture f) => new() { Repository = await f.RepositoryNameAsync() };
    // Controlled cursor bytes exercise opaque transport/persistence only; this fixture does not implement Rust's directory cursor algorithm.
    private static ListTreeResponse Page(ListTreeRequest input)
    {
        var prefix = input.Directory.Length == 0 ? "" : input.Directory + "/";
        var result = new ListTreeResponse { Status = ReadStatus.Found, Execution = new() { WorkUnits = 10 } };
        if (input.HasContinuation) result.Entries.Add(new TreeEntry { Path = prefix + "zz.cs", SizeBytes = 9 });
        else
        {
            result.Entries.Add(new TreeEntry { Path = prefix + "module", Directory = true });
            result.Entries.Add(new TreeEntry { Path = prefix + "z.cs", SizeBytes = 10 });
            result.Continuation = ByteString.CopyFromUtf8("next");
        }
        return result;
    }
}
