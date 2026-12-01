using Corfedo.Troupe.Testing;
using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Data.Entities.Identity;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.History;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.Reads.Content;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Corfedo.Testing.Hosting.Search.SearchWorld;
using static Corfedo.Testing.Application.Search.ReadEventsCapture;
using Corfedo.Contracts.Repositories;
using Corfedo.Features.Engine;

namespace Corfedo.Features.Tests.Search.Reads.Content;

[Trait("Category", "Integration")]
public sealed class ReadCodeChunksTests
{
    // The Gateway resolves the address to the serving build and preserve span identity, one-based lines and UTF-8 highlights, clamp the byte budget and use no warm SQL commands with no connection during engine work.
    // The single read event contains only counts/provenance; chunk content never enters history or continuation storage.
    [Fact]
    public async Task Warm_chunk_read_preserves_bytes_spans_and_current_authority()
    {
        var captured = Capture(); await using var f = await Fixture(captured, new() { MaximumContentBytes = 8 }, observeSessions: true); var file = await Address(f);
        var route = (await f.PrepareAsync()).Repositories.Single(); await WarmAsync(f); var open = -1;
        f.First.OnReadChunks = f.Second.OnReadChunks = async (_, context) =>
        { open = await f.Serving.Forge.Observation.Probe.OpenConnectionsAsync(context.CancellationToken); return Page(); };
        f.Commands.Reset(); var result = await f.Serving.Forge.Search(false).InvokeAsync(Request(file) with { MaximumBytes = 100 }, f.Authority, TestContext.Current.CancellationToken);
        AssertWarm(f); Assert.Equal(0, open); Assert.Equal(CodeReadStatus.Found, result.Status);
        Assert.Equal((file.Repository, file.Path, route.Revision), (result.Repository, result.Path, result.Revision));
        var chunk = Assert.Single(result.Chunks); Assert.Equal("é\nx\n", chunk.Content); Assert.Equal(new CodeByteRange { Start = 10, End = 15 }, chunk.Bytes);
        Assert.Equal(new CodeByteRange { Start = 0, End = 2 }, Assert.Single(chunk.Highlights)); Assert.Equal(new CodeLineRange { Start = 4, End = 5 }, chunk.Lines);
        var wire = Assert.Single(f.First.ChunkRequests.Concat(f.Second.ChunkRequests)); Assert.Equal(8u, wire.Options.MaxBytes);
        Assert.Equal(2u, wire.Options.ContextLines); Assert.Equal(10u, wire.Options.MaxChunks);
        Assert.Equal(EngineGuid.ToBytes(route.BuildId!.Value), wire.File.Build.Build.BuildId); Assert.Equal(file.Path, wire.File.Path);
        Assert.Equal((ulong)f.Serving.RepositoryId, Assert.Single(wire.Scope.RepositoryIds));
        Assert.Equal(10ul, Assert.Single(wire.Spans).Start); Assert.Equal(12ul, wire.Spans[0].End);
        var read = Assert.Single(captured.Messages); Assert.Equal(GatewayReadCompletedKind.SourceChunks, read.Kind); Assert.Equal(1, read.ResultCount);
        Assert.Equal(f.Serving.RepositoryId, read.RepositoryId); Assert.Null(read.Search); Assert.False(read.RecordsHistory);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured); await using var db = f.Serving.Forge.Identity.TenantDb();
        Assert.Empty(await db.SearchHistoryEntries.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // Invalid bounds/spans fail before application SQL or an engine call. Empty spans are legal and send explicit finite defaults to the engine.
    [Fact]
    public async Task Input_bounds_and_default_window_are_explicit()
    {
        var captured = Capture(); await using var f = await Fixture(captured); var file = await Address(f); var gateway = f.Serving.Forge.Search(false); var request = Request(file); f.Commands.Reset();
        foreach (var invalid in new[] { request with { MaximumBytes = 0 }, request with { MaximumBytes = 1048577 }, request with { MaximumChunks = 0 },
            request with { MaximumChunks = 101 }, request with { ContextLines = -1 }, request with { ContextLines = 1001 }, request with { File = file with { Path = "../code.cs" } },
            request with { Spans = [new() { Start = 2, End = 1 }] }, request with { Spans = [new() { Start = 0, End = 33554433 }] },
            request with { Spans = Enumerable.Repeat(new CodeByteRange { Start = 0, End = 0 }, 1001).ToArray() } })
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(invalid, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Empty(f.Commands.Commands); Assert.Equal(0, Calls(f));
        f.First.OnReadChunks = f.Second.OnReadChunks = (_, _) => { var page = Page(); page.Chunks[0].Highlights.Clear(); return Task.FromResult(page); };
        Assert.Equal(CodeReadStatus.Found, (await gateway.InvokeAsync(new ReadCodeChunksRequest { File = file }, f.Authority, TestContext.Current.CancellationToken)).Status);
        var wire = Assert.Single(f.First.ChunkRequests.Concat(f.Second.ChunkRequests)); Assert.Empty(wire.Spans);
        Assert.Equal(16384u, wire.Options.MaxBytes); Assert.Equal(10u, wire.Options.MaxChunks); Assert.Equal(2u, wire.Options.ContextLines);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // Published input ceilings admit 1000 spans, 100 chunks, 1000 context lines and one MiB of source, including escaped content.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Maximum_chunk_response_preserves_all_content_including_json_escaping(bool remote)
    {
        var captured = Capture(); await using var f = await Fixture(captured); var file = await Address(f); var escaped = false;
        f.First.OnReadChunks = f.Second.OnReadChunks = (_, _) =>
        {
            var result = new ReadChunksResponse { Status = ReadStatus.Found, Execution = new() { WorkUnits = 1000 } }; ulong offset = 0;
            for (var i = 0; i < 100; i++)
            {
                var content = escaped ? new string('\u0001', 10485) : new string('x', i == 99 ? 10561 : 10485);
                result.Chunks.Add(new SourceChunk { Range = new() { Start = offset, End = offset + (ulong)content.Length }, StartLine = (uint)i + 1, EndLine = (uint)i + 1, Content = content });
                offset += (ulong)content.Length + 1;
            }
            return Task.FromResult(result);
        };
        var request = new ReadCodeChunksRequest { File = file, MaximumBytes = 1048576, MaximumChunks = 100, ContextLines = 1000,
            Spans = Enumerable.Range(0, 1000).Select(i => new CodeByteRange { Start = (ulong)i, End = (ulong)i }).ToArray() };
        var result = await f.Serving.Forge.Search(remote).InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(100, result.Chunks.Count); Assert.Equal(1048576, result.Chunks.Sum(x => Encoding.UTF8.GetByteCount(x.Content))); Assert.False(result.Truncated);
        var wire = Assert.Single(f.First.ChunkRequests.Concat(f.Second.ChunkRequests)); Assert.Equal(1000, wire.Spans.Count);
        Assert.Equal(1000u, wire.Options.ContextLines); Assert.Equal(100u, wire.Options.MaxChunks); Assert.Equal(1048576u, wire.Options.MaxBytes);
        escaped = true;
        Assert.Equal(100, (await f.Serving.Forge.Search(remote).InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken)).Chunks.Count);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // Truncated windows and work-limited unavailable results remain distinct from complete empty output. An unknown revision is stale
    // without an engine call and never substitutes the serving build; engine failures for the resolved build are unavailable.
    [Fact]
    public async Task Truncation_partial_execution_and_unresolved_revisions_are_explicit()
    {
        var captured = Capture(); await using var f = await Fixture(captured); var file = await Address(f); var gateway = f.Serving.Forge.Search(false); var request = Request(file);
        var stale = await gateway.InvokeAsync(request with { File = file with { Revision = "0000000" } }, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal((CodeReadStatus.Stale, null, (await f.PrepareAsync()).Repositories.Single().Revision), (stale.Status, stale.Revision, stale.CurrentRevision));
        Assert.Empty(stale.Chunks); Assert.Equal(0, Calls(f));
        f.First.OnReadChunks = f.Second.OnReadChunks = (_, _) => { var page = Page(); page.Truncated = true; return Task.FromResult(page); };
        Assert.True((await gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken)).Truncated);
        foreach (var status in new[] { ReadStatus.NotFound, ReadStatus.StalePin, ReadStatus.Unavailable, ReadStatus.InvalidReference })
        {
            f.First.OnReadChunks = f.Second.OnReadChunks = (_, _) => Task.FromResult(new ReadChunksResponse { Status = status,
                Execution = new() { PartialReasons = { status == ReadStatus.Unavailable ? new[] { PartialReason.WorkLimit } : [] } } });
            var result = await gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken); Assert.Empty(result.Chunks);
            Assert.Equal(status == ReadStatus.NotFound ? CodeReadStatus.NotFound : CodeReadStatus.Unavailable, result.Status);
            Assert.Equal(status == ReadStatus.Unavailable ? new[] { SearchPartialReason.WorkLimit } : [], result.Execution!.PartialReasons);
        }
        Assert.Equal(2, captured.Messages.Count(x => x.Outcome == GatewayReadCompletedOutcome.Partial)); await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // A span larger than the byte limit returns the chunk cut at the limit with the span's highlight clipped to the chunk.
    [Fact]
    public async Task Span_larger_than_the_byte_limit_returns_a_clipped_highlight()
    {
        var captured = Capture(); await using var f = await Fixture(captured); var file = await Address(f);
        f.First.OnReadChunks = f.Second.OnReadChunks = (_, _) =>
        { var page = Page(); page.Truncated = true; page.Chunks[0].Highlights[0].End = 5; return Task.FromResult(page); };
        var result = await f.Serving.Forge.Search(false).InvokeAsync(Request(file) with { Spans = [new() { Start = 10, End = 40 }], MaximumBytes = 5 },
            f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(CodeReadStatus.Found, result.Status); Assert.True(result.Truncated);
        var chunk = Assert.Single(result.Chunks); Assert.Equal(15ul, chunk.Bytes.End); Assert.Equal(new CodeByteRange { Start = 0, End = 5 }, Assert.Single(chunk.Highlights));
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // Invalid ranges, ordering, foreign or misaligned highlights, excessive content and untrustworthy execution summaries are rejected after one attempt without leaking source.
    [Fact]
    public async Task Invalid_engine_chunks_never_become_application_content()
    {
        var captured = Capture(); await using var f = await Fixture(captured); var file = await Address(f); var request = Request(file) with { MaximumBytes = 5 };
        var faults = new[] { "range", "order", "line", "highlight", "clipped", "utf8", "bytes", "work", "status", "count", "partial_reason" };
        foreach (var fault in faults)
        {
            f.First.OnReadChunks = f.Second.OnReadChunks = (input, _) =>
            {
                var page = Page(); var chunk = page.Chunks[0];
                switch (fault)
                {
                    case "range": chunk.Range.End++; break;
                    case "order": page.Chunks.Add(chunk.Clone()); break;
                    case "line": chunk.EndLine = chunk.StartLine - 1; break;
                    case "highlight": chunk.Highlights[0].End = 3; break;
                    case "clipped": chunk.Highlights[0].Start = 2; chunk.Highlights[0].End = 5; break;
                    case "utf8": chunk.Highlights[0].End = 1; break;
                    case "bytes": chunk.Content += "x"; chunk.Range.End++; break;
                    case "work": page.Execution.WorkUnits = input.Budget.MaxWorkUnits + 1; break;
                    case "status": page.Status = ReadStatus.NotFound; break;
                    case "count": page.Chunks.AddRange(Enumerable.Repeat(chunk.Clone(), 10)); break;
                    case "partial_reason": page.Execution.PartialReasons.Add(PartialReason.Unspecified); break;
                }
                return Task.FromResult(page);
            };
            // A requested half-code-point span still cannot authorize a malformed engine highlight.
            // A highlight inside a larger span must be its whole overlap with the chunk, not any part of it.
            var input = fault switch { "utf8" => request with { Spans = [new() { Start = 10, End = 11 }] },
                "clipped" => request with { Spans = [new() { Start = 10, End = 40 }] }, _ => request };
            Assert.Equal(FailureCode.Unavailable, (await Assert.ThrowsAsync<OperationFailure>(() => f.Serving.Forge.Search(false).InvokeAsync(input, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        }
        Assert.Equal(faults.Length, Calls(f)); await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // Actor/repository revocation and canonical deletion during an engine call deny every chunk. A subsequent read fails without another engine
    // call: a disabled actor as permission_denied, a repository that is no longer readable as repository_not_found.
    [Theory]
    [InlineData("actor")]
    [InlineData("permission")]
    [InlineData("deletion")]
    public async Task Current_access_fences_chunk_content(string fence)
    {
        var captured = Capture(); await using var f = await Fixture(captured); var file = await Address(f);
        f.First.OnReadChunks = f.Second.OnReadChunks = async (_, _) =>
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
            return Page();
        };
        foreach (var expected in new[] { FailureCode.PermissionDenied, fence == "actor" ? FailureCode.PermissionDenied : FailureCode.RepositoryNotFound })
            Assert.Equal(expected, (await Assert.ThrowsAsync<OperationFailure>(() => f.Serving.Forge.Search(false)
                .InvokeAsync(Request(file), f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Equal(1, Calls(f)); await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // The primary receives the full allowance and uncertain work prevents a retry; cancellation releases all permits.
    [Fact]
    public async Task Full_primary_work_and_cancellation_are_bounded()
    {
        var captured = Capture(); await using var f = await Fixture(captured, new() { MaximumWorkUnits = 100 }); var file = await Address(f); var gateway = f.Serving.Forge.Search(false);
        var request = Request(file) with { MaximumWorkUnits = 1000 }; var count = 0;
        f.First.OnReadChunks = f.Second.OnReadChunks = (_, _) => Interlocked.Increment(ref count) == 1
            ? throw new RpcException(new(StatusCode.Unavailable, "Controlled chunk transport loss.")) : Task.FromResult(Page());
        Assert.Equal(CodeReadStatus.Unavailable, (await gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken)).Status);
        var sent = Assert.Single(f.First.ChunkRequests.Concat(f.Second.ChunkRequests));
        Assert.Equal(100ul, sent.Budget.MaxWorkUnits);
        f.First.OnReadChunks = f.Second.OnReadChunks = (_, _) => throw new RpcException(new(StatusCode.InvalidArgument, "Controlled invalid span boundary."));
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code); Assert.Equal(2, Calls(f));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.First.OnReadChunks = f.Second.OnReadChunks = async (_, context) => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, context.CancellationToken); return new(); };
        using var cancellation = new CancellationTokenSource(); var pending = gateway.InvokeAsync(request, f.Authority, cancellation.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); cancellation.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await Corfedo.Testing.Processes.Eventual.UntilAsync(() => Task.FromResult(captured.Messages.Count == 3), "cancelled chunk event");
        f.First.OnReadChunks = f.Second.OnReadChunks = (_, _) => Task.FromResult(Page());
        Assert.Equal(CodeReadStatus.Found, (await gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken)).Status); await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // After a cutover to another commit, a read of the previous revision uses the retained build and a read without revision the
    // serving one. Once retention ends the previous revision is stale with the serving revision and never substitutes the serving build.
    [Fact]
    public async Task Revision_reads_use_the_retained_build_until_retention_ends()
    {
        var captured = Capture(); await using var f = await Fixture(captured); var file = await Address(f); var gateway = f.Serving.Forge.Search(false);
        var previous = (await f.PrepareAsync()).Repositories.Single();
        f.Serving.Forge.Commit = new('b', 40); await f.PublishReplacementAsync();
        var current = (await f.PrepareAsync()).Repositories.Single(); Assert.NotEqual(previous.Revision, current.Revision);
        var retained = await gateway.InvokeAsync(Request(file with { Revision = previous.Revision![..7] }), f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal((CodeReadStatus.Found, previous.Revision), (retained.Status, retained.Revision));
        var serving = await gateway.InvokeAsync(Request(file), f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal((CodeReadStatus.Found, current.Revision), (serving.Status, serving.Revision));
        Assert.Equal(new[] { previous.BuildId, current.BuildId }.Order(), f.First.ChunkRequests.Concat(f.Second.ChunkRequests).Select(x => (Guid?)EngineGuid.FromBytes(x.File.Build.Build.BuildId)).Order());
        await using (var db = f.Serving.Forge.Identity.TenantDb())
        {
            await using var transaction = await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
            await db.RepositoryPublications.ExecuteUpdateAsync(u => u.SetProperty(x => x.RetainUntil, DateTimeOffset.UtcNow.AddSeconds(-1)), cancellationToken: TestContext.Current.CancellationToken);
            (await db.TenantRoutingStates.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).Revision++;
            await db.SaveAuthorityAsync(); await transaction.CommitAsync(TestContext.Current.CancellationToken);
        }
        await f.Serving.Forge.WaitForReadStateAsync();
        var stale = await gateway.InvokeAsync(Request(file with { Revision = previous.Revision }), f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal((CodeReadStatus.Stale, null, current.Revision), (stale.Status, stale.Revision, stale.CurrentRevision)); Assert.Empty(stale.Chunks);
        Assert.Equal(2, Calls(f)); await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    private static async Task<CallFixture> Fixture(ReadEvents captured, ReadExecutionOptions? limits = null, bool observeSessions = false)
    {
        var f = await CallFixture.CreateAsync(TestOperations.Register, limits is null ? null : ProfileHost.Values(limits), builder =>
        {
            builder.ReplaceForTest<ReadCodeChunksHandler>(ProfileHost.Owner, ServiceDescriptor.Scoped(provider => ActivatorUtilities.CreateInstance<ReadCodeChunksHandler>(provider, captured.Events(provider))));
        }, observeSessions: observeSessions);
        f.First.OnReadChunks = f.Second.OnReadChunks = (_, _) => Task.FromResult(Page()); return f;
    }
    private static int Calls(CallFixture f) => f.First.ChunkRequests.Count + f.Second.ChunkRequests.Count;
    private static async Task<CodeFileAddress> Address(CallFixture f) => new() { Repository = await f.RepositoryNameAsync(), Path = "src/code.cs" };
    private static ReadCodeChunksRequest Request(CodeFileAddress file) => new() { File = file, Spans = [new() { Start = 10, End = 12 }] };
    // Controlled windows test Gateway validation/mapping; the fixture does not reproduce Rust's source-window algorithm.
    private static ReadChunksResponse Page() => new() { Status = ReadStatus.Found, Execution = new() { WorkUnits = 10 }, Chunks =
        { new SourceChunk { Range = new() { Start = 10, End = 15 }, StartLine = 4, EndLine = 5, Content = "é\nx\n", Highlights = { new ByteRange { Start = 0, End = 2 } } } } };
}
