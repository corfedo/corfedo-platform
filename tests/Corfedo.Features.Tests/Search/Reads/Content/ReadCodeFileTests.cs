using Corfedo.Troupe.Testing;
using static Corfedo.Testing.Application.Search.EngineReadResponses;
using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Data.Entities.Identity;
using Corfedo.Features.Search.History;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.Reads.Content;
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
public sealed class ReadCodeFileTests
{
    // The published one-MiB file ceiling succeeds intact on both transports; deployment configuration cannot exceed that engine bound.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Maximum_file_response_preserves_all_bytes(bool remote)
    {
        Assert.Throws<InvalidOperationException>(() => new ReadExecutionOptions { MaximumContentBytes = 0 }.Validate());
        Assert.Throws<InvalidOperationException>(() => new ReadExecutionOptions { MaximumContentBytes = 1048577 }.Validate());
        var captured = Capture(); await using var f = await Fixture(captured); var file = await Address(f);
        var bytes = ByteString.CopyFrom(Enumerable.Repeat((byte)'a', 1024 * 1024).ToArray());
        f.First.OnReadFile = f.Second.OnReadFile = (request, _) => Task.FromResult(new ReadFileResponse
        { File = request.File.Clone(), Status = ReadStatus.Found, Path = request.File.Path, Language = "text", Content = bytes,
            FileSizeBytes = (ulong)bytes.Length, ReturnedRange = new() { End = (ulong)bytes.Length }, StartLine = 1, EndLine = 1, LineCount = 1 });
        var result = await f.Serving.Forge.Search(remote).InvokeAsync(new ReadCodeFileRequest { File = file, MaximumBytes = bytes.Length }, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(CodeReadStatus.Found, result.Status); Assert.Equal(bytes.Span.ToArray(), result.Content); Assert.False(result.Truncated);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // Both application transports read the serving build's file by repository name and path with bounded bytes and no warm SQL
    // commands, without a product connection during engine work. File events carry the repository and never record search history.
    [Fact]
    public async Task Warm_file_read_resolves_the_address_to_the_serving_build()
    {
        var captured = Capture(); await using var f = await Fixture(captured, new() { MaximumContentBytes = 4 }, observeSessions: true);
        var file = await Address(f); var route = (await f.PrepareAsync()).Repositories.Single(); await WarmAsync(f); var open = -1;
        f.First.OnReadFile = f.Second.OnReadFile = async (request, context) =>
        { open = await f.Serving.Forge.Observation.Probe.OpenConnectionsAsync(context.CancellationToken); return Found(request); };
        f.Commands.Reset();
        var result = await f.Serving.Forge.Search(false).InvokeAsync(new ReadCodeFileRequest { File = file, Bytes = new() { Start = 2, End = 10 }, MaximumBytes = 8 }, f.Authority, TestContext.Current.CancellationToken);
        AssertWarm(f); Assert.Equal(0, open); Assert.Equal(CodeReadStatus.Found, result.Status);
        Assert.Equal((file.Repository, file.Path, route.Revision), (result.Repository, result.Path, result.Revision)); Assert.Null(result.CurrentRevision);
        Assert.Equal("2345", Encoding.UTF8.GetString(result.Content)); Assert.Equal(new CodeByteRange { Start = 2, End = 6 }, result.Bytes);
        Assert.True(result.Truncated); Assert.True(result.LastLinePartial); Assert.Equal(12ul, result.FileSizeBytes);
        var sent = Assert.Single(f.First.FileRequests.Concat(f.Second.FileRequests)); Assert.Equal(4u, sent.MaxBytes);
        Assert.Equal(EngineGuid.ToBytes(route.BuildId!.Value), sent.File.Build.Build.BuildId); Assert.Equal(file.Path, sent.File.Path);
        Assert.Equal((ulong)f.Serving.RepositoryId, Assert.Single(sent.Scope.RepositoryIds));
        var read = Assert.Single(captured.Messages); Assert.Equal(GatewayReadCompletedKind.File, read.Kind); Assert.Null(read.Search);
        Assert.Equal(f.Serving.RepositoryId, read.RepositoryId); Assert.Null(read.Search); Assert.False(read.RecordsHistory);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
        await using var db = f.Serving.Forge.Identity.TenantDb(); Assert.Empty(await db.SearchHistoryEntries.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));
    }

    // Lines are one-based and inclusive. A line read sends the line range; a byte bound ends it after the last complete line that
    // fits, or inside a first line longer than the bound. Line metadata inconsistent with the bytes or the request is rejected.
    [Fact]
    public async Task File_reads_take_line_or_byte_ranges_and_reject_inconsistent_lines()
    {
        var captured = Capture(); await using var f = await Fixture(captured); var file = await Address(f); var gateway = f.Serving.Forge.Search(false);
        var text = "a\nbc\n\nd";
        f.First.OnReadFile = f.Second.OnReadFile = (request, _) => Task.FromResult(Found(request, text));
        async Task<(string, uint, uint, uint, bool, bool)> Read(CodeLineSelection? lines = null, CodeByteRange? bytes = null, int maximumBytes = 100)
        {
            var result = await gateway.InvokeAsync(new ReadCodeFileRequest { File = file, Lines = lines, Bytes = bytes, MaximumBytes = maximumBytes }, f.Authority, TestContext.Current.CancellationToken);
            Assert.Equal(CodeReadStatus.Found, result.Status);
            return (Encoding.UTF8.GetString(result.Content), result.Lines!.Start, result.Lines.End, result.LineCount, result.Truncated, result.LastLinePartial);
        }
        Assert.Equal(("a\nbc\n\nd", 1u, 4u, 4u, false, false), await Read());
        Assert.Equal(("bc\n\n", 2u, 3u, 4u, false, false), await Read(new() { Start = 2, End = 3 }));
        Assert.Equal(("bc\n\nd", 2u, 4u, 4u, false, false), await Read(new() { Start = 2 }));
        Assert.Equal(("d", 4u, 4u, 4u, false, false), await Read(new() { Start = 4, End = 9 }));
        Assert.Equal(("", 3u, 2u, 4u, false, false), await Read(new() { Start = 3, End = 2 }));
        Assert.Equal(("", 5u, 4u, 4u, false, false), await Read(new() { Start = 5 }));
        Assert.Equal(("a\n", 1u, 1u, 4u, true, false), await Read(maximumBytes: 4));
        Assert.Equal(("b", 2u, 2u, 4u, true, true), await Read(new() { Start = 2 }, maximumBytes: 1));
        Assert.Equal(("a\nb", 1u, 2u, 4u, false, true), await Read(bytes: new() { Start = 0, End = 3 }));
        Assert.Equal(("", 3u, 2u, 4u, false, false), await Read(bytes: new() { Start = 5, End = 5 }));
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new ReadCodeFileRequest { File = file, Lines = new() { Start = 6 } },
            f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        text = "";
        Assert.Equal(("", 1u, 0u, 0u, false, false), await Read());
        text = "a\nbc\n\nd";
        foreach (var fault in new[] { "count", "empty-count", "start", "end", "order", "empty-range", "span", "line-start", "partial", "cut" })
        {
            f.First.OnReadFile = f.Second.OnReadFile = (request, _) =>
            {
                var response = Found(request, text);
                switch (fault)
                {
                    case "count": response.LineCount = 3; break;
                    case "empty-count": response.LineCount = 0; response.EndLine = 0; response.StartLine = 1; response.Content = ByteString.Empty;
                        response.ReturnedRange = new() { Start = 0, End = 0 }; break;
                    case "start": response.StartLine = 0; break;
                    case "end": response.EndLine = 5; break;
                    case "order": response.StartLine = 3; response.EndLine = 2; break;
                    case "empty-range": response.EndLine = response.StartLine; break;
                    case "span": response.StartLine = 1; response.EndLine = 4; break;
                    case "line-start": response.StartLine = 1; response.EndLine = 2; break;
                    case "partial": response.LastLinePartial = !response.LastLinePartial; break;
                    case "cut": response.Truncated = false; break;
                }
                return Task.FromResult(response);
            };
            var (lines, bytes) = fault switch
            {
                "empty-range" => ((CodeLineSelection?)null, new CodeByteRange { Start = 6, End = 6 }), "span" => (null, new CodeByteRange { Start = 0, End = 3 }),
                "empty-count" => (null, new CodeByteRange { Start = 0, End = 0 }), "line-start" => (new CodeLineSelection { Start = 2, End = 2 }, null),
                "cut" => (new CodeLineSelection { Start = 1 }, null), _ => (null, null)
            };
            Assert.Equal(FailureCode.Unavailable, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new ReadCodeFileRequest { File = file, Lines = lines, Bytes = bytes,
                MaximumBytes = fault == "cut" ? 4 : null }, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        }
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // An absent path is notFound at the resolved revision; unsuccessful engine statuses for the resolved build are unavailable.
    // No unsuccessful result carries content, and an unknown repository name fails as repository_not_found before any engine call.
    [Fact]
    public async Task Missing_paths_and_unsuccessful_statuses_have_explicit_payload_free_results()
    {
        var captured = Capture(); await using var f = await Fixture(captured); var file = await Address(f); var gateway = f.Serving.Forge.Search(false);
        var revision = (await f.PrepareAsync()).Repositories.Single().Revision;
        Assert.Equal(FailureCode.RepositoryNotFound, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new ReadCodeFileRequest { File = file with { Repository = "example.test/missing" } },
            f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Empty(f.First.FileRequests); Assert.Empty(f.Second.FileRequests);
        foreach (var (status, expected) in new[] { (ReadStatus.NotFound, CodeReadStatus.NotFound), (ReadStatus.StalePin, CodeReadStatus.Unavailable),
            (ReadStatus.Unavailable, CodeReadStatus.Unavailable), (ReadStatus.OutOfScope, CodeReadStatus.Unavailable) })
        {
            f.First.OnReadFile = f.Second.OnReadFile = (request, _) => Task.FromResult(new ReadFileResponse { File = request.File.Clone(), Status = status });
            var result = await gateway.InvokeAsync(new ReadCodeFileRequest { File = file }, f.Authority, TestContext.Current.CancellationToken);
            Assert.Equal(expected, result.Status); Assert.Equal((file.Repository, file.Path), (result.Repository, result.Path));
            Assert.Equal(expected == CodeReadStatus.NotFound ? revision : null, result.Revision); Assert.Empty(result.Content); Assert.Null(result.Lines);
        }
        f.First.OnReadFile = f.Second.OnReadFile = (request, _) => Task.FromResult(new ReadFileResponse { File = request.File.Clone(), Status = ReadStatus.InvalidReference });
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new ReadCodeFileRequest { File = file, Lines = new() { Start = 9 } },
            f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // Exactly one transport failover can read the same file on another complete READY replica. Responses for another build or path are rejected without retry or content delivery.
    [Fact]
    public async Task Transport_failover_preserves_the_file_and_rejects_forged_response_identity()
    {
        var captured = Capture(); await using var f = await Fixture(captured); var file = await Address(f); var count = 0;
        f.First.OnReadFile = f.Second.OnReadFile = (request, _) => Interlocked.Increment(ref count) == 1
            ? throw new RpcException(new(StatusCode.Unavailable, "Controlled file transport loss.")) : Task.FromResult(Found(request));
        var gateway = f.Serving.Forge.Search(false);
        Assert.Equal(CodeReadStatus.Found, (await gateway.InvokeAsync(new ReadCodeFileRequest { File = file }, f.Authority, TestContext.Current.CancellationToken)).Status);
        Assert.Single(f.First.FileRequests); Assert.Single(f.Second.FileRequests);
        Assert.Equal(f.First.FileRequests.Single().File, f.Second.FileRequests.Single().File);
        foreach (var forged in new Action<ReadFileResponse>[] { x => x.File.Build.Build.BuildId = EngineGuid.ToBytes(Guid.NewGuid()), x => x.File.Path = "src/other.cs",
            x => x.Path = "src/other.cs" })
        {
            f.First.OnReadFile = f.Second.OnReadFile = (request, _) => { var result = Found(request); forged(result); return Task.FromResult(result); };
            Assert.Equal(FailureCode.Unavailable, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(new ReadCodeFileRequest { File = file }, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        }
        Assert.Equal(5, f.First.FileRequests.Count + f.Second.FileRequests.Count);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // Actor/repository access revocation or canonical deletion during the engine call denies all file data, even while its exact build is loaded.
    [Theory]
    [InlineData("actor")]
    [InlineData("permission")]
    [InlineData("deletion")]
    public async Task Revocation_after_engine_execution_denies_the_entire_read(string fence)
    {
        var captured = Capture(); await using var f = await Fixture(captured); var file = await Address(f);
        f.First.OnReadFile = f.Second.OnReadFile = async (request, _) =>
        {
            if (fence == "deletion")
            {
                long revision;
                await using (var db = f.Serving.Forge.Identity.TenantDb()) revision = (await db.Repositories.SingleAsync()).Revision;
                await f.Serving.Forge.Gateway(false).InvokeAsync(new DeleteRepositoryRequest { RepositoryId = f.Serving.RepositoryId, ExpectedRevision = revision }, f.Authority);
            }
            else if (fence == "permission")
            {
                await using var db = f.Serving.Forge.Identity.TenantDb(); await using var transaction = await db.Database.BeginTransactionAsync();
                (await db.Memberships.SingleAsync(x => x.ActorId == f.Authority.ActorId)).Role = MembershipRole.Member;
                (await db.TenantAccessStates.SingleAsync()).Revision++; await db.SaveAuthorityAsync(); await transaction.CommitAsync();
            }
            else
            {
                await using var db = f.Serving.Forge.Identity.SystemDb();
                (await db.Actors.SingleAsync(x => x.ActorId == f.Authority.ActorId)).State = Corfedo.Data.Entities.Identity.ActorState.Disabled;
                await db.SaveAuthorityAsync();
            }
            await f.Serving.Forge.WaitForFeedAsync();
            return Found(request);
        };
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => f.Serving.Forge.Search(false)
            .InvokeAsync(new ReadCodeFileRequest { File = file }, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Equal(1, f.First.FileRequests.Count + f.Second.FileRequests.Count);
        Assert.Equal(GatewayReadCompletedOutcome.Failed, Assert.Single(captured.Messages).Outcome);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // A read keeps the build it was admitted on when that build's retention ends during the engine call: the node holds the
    // build for the read deadline after RetainUntil, and confirmation judges retention at admission.
    [Fact]
    public async Task Retention_end_during_engine_execution_keeps_the_admitted_build()
    {
        var captured = Capture(); await using var f = await Fixture(captured); var file = await Address(f);
        var route = (await f.PrepareAsync()).Repositories.Single();
        f.First.OnReadFile = f.Second.OnReadFile = async (request, _) =>
        {
            f.First.OnReadFile = f.Second.OnReadFile = (other, _) => Task.FromResult(Found(other));
            DateTimeOffset admitted;
            await using (var db = f.Serving.Forge.Identity.TenantDb())
                admitted = await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync();
            f.Serving.Forge.Commit = new('b', 40); await f.PublishReplacementAsync();
            await using (var db = f.Serving.Forge.Identity.TenantDb())
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                await db.RepositoryPublications.ExecuteUpdateAsync(u => u.SetProperty(x => x.RetainUntil, admitted));
                (await db.TenantRoutingStates.SingleAsync()).Revision++;
                await db.SaveAuthorityAsync(); await transaction.CommitAsync();
            }
            await f.Serving.Forge.WaitForReadStateAsync();
            return Found(request);
        };
        var gateway = f.Serving.Forge.Search(false);
        var result = await gateway.InvokeAsync(new ReadCodeFileRequest { File = file, DeadlineMilliseconds = 60_000 }, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal((CodeReadStatus.Found, route.Revision), (result.Status, result.Revision));
        var stale = await gateway.InvokeAsync(new ReadCodeFileRequest { File = file with { Revision = route.Revision } }, f.Authority, TestContext.Current.CancellationToken);
        Assert.Equal(CodeReadStatus.Stale, stale.Status); Assert.NotEqual(route.Revision, stale.CurrentRevision);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    // Invalid byte limits, ranges, paths and revisions fail before authority SQL; caller cancellation reaches the engine and releases
    // admission so a subsequent read succeeds.
    [Fact]
    public async Task Bounds_and_cancellation_fail_without_leaking_permits()
    {
        var captured = Capture(); await using var f = await Fixture(captured); var file = await Address(f); var gateway = f.Serving.Forge.Search(false);
        f.Commands.Reset();
        var invalid = new ReadCodeFileRequest[] { new() { File = file, MaximumBytes = 0 }, new() { File = file, MaximumBytes = 1048577 },
            new() { File = file, Bytes = new() { Start = 3, End = 2 } }, new() { File = file, Lines = new() { Start = 0 } },
            new() { File = file, Lines = new() { Start = 3, End = 1 } }, new() { File = file, Lines = new() { Start = 1 }, Bytes = new() { Start = 0, End = 1 } },
            new() { File = file with { Path = "../code.cs" } }, new() { File = file with { Path = "" } }, new() { File = file with { Path = "src/" } },
            new() { File = file with { Revision = "abc" } }, new() { File = file with { Revision = "not-a-sha" } } };
        foreach (var request in invalid)
            Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => gateway.InvokeAsync(request, f.Authority, TestContext.Current.CancellationToken).AsTask())).Code);
        Assert.Empty(f.Commands.Commands); Assert.Empty(f.First.FileRequests); Assert.Empty(f.Second.FileRequests);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.First.OnReadFile = f.Second.OnReadFile = async (_, context) =>
        { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, context.CancellationToken); return new(); };
        using var cancellation = new CancellationTokenSource();
        var pending = gateway.InvokeAsync(new ReadCodeFileRequest { File = file }, f.Authority, cancellation.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); cancellation.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        // The Gateway rejects every invalid request, so each invalid request and the cancelled read record one event.
        await Corfedo.Testing.Processes.Eventual.UntilAsync(() => Task.FromResult(captured.Messages.Count == invalid.Length + 1), "cancelled file event");
        f.First.OnReadFile = f.Second.OnReadFile = (request, _) => Task.FromResult(Found(request));
        Assert.Equal(CodeReadStatus.Found, (await gateway.InvokeAsync(new ReadCodeFileRequest { File = file }, f.Authority, TestContext.Current.CancellationToken)).Status);
        await DrainAsync(f.Serving.Forge.GatewayServices, f.Serving.Forge.GatewayDestination, captured);
    }

    private static async Task<CallFixture> Fixture(ReadEvents captured, ReadExecutionOptions? limits = null, bool observeSessions = false)
    {
        var f = await CallFixture.CreateAsync(TestOperations.Register, limits is null ? null : ProfileHost.Values(limits), builder =>
        {
            builder.ReplaceForTest<ReadCodeFileHandler>(ProfileHost.Owner, ServiceDescriptor.Scoped(provider => ActivatorUtilities.CreateInstance<ReadCodeFileHandler>(provider, captured.Events(provider))));
        }, observeSessions: observeSessions);
        f.First.OnReadFile = f.Second.OnReadFile = (request, _) => Task.FromResult(Found(request)); return f;
    }
    private static async Task<CodeFileAddress> Address(CallFixture f) => new() { Repository = await f.RepositoryNameAsync(), Path = "src/code.cs" };
}
