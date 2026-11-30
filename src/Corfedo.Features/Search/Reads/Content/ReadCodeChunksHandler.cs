using System.Diagnostics;
using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Grpc.Core;
using Corfedo.Features.Engine;
using Corfedo.Features.Search.Engine;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.History;

namespace Corfedo.Features.Search.Reads.Content;

public sealed class ReadCodeChunksHandler(CodeReads reads, ICurrentActor caller, ReadExecutionOptions limits,
    ReadAdmission admission, ReplicaSelector selector, EngineConnections connections,
    GatewayReadEvents events) : IOperationHandler<ReadCodeChunksRequest, ReadCodeChunksResponse>
{
    public async ValueTask<ReadCodeChunksResponse> Handle(ReadCodeChunksRequest request, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var outcome = GatewayReadCompletedOutcome.Failed;
        var count = 0;
        var partial = false;
        long? repositoryId = null;
        try
        {
            using var budget = new ReadBudget(limits, request.DeadlineMilliseconds, request.MaximumWorkUnits, ct);
            budget.Check();
            // Spans end within the largest file of 32 MiB (CodeReadLimits.MaximumFileBytes).
            if (request.File is not { } file
                || request.ContextLines is < 0 or > 1000 || request.MaximumChunks is < 1 or > 100
                || request.MaximumBytes is < 1 or > CodeReadLimits.MaximumContentBytes
                || request.Spans is null || request.Spans.Count > 1000
                || request.Spans.Any(x => x is null || x.End < x.Start || x.End > 32UL * 1024 * 1024))
            {
                throw new OperationFailure(FailureCode.InvalidArgument,
                    "Chunk reads require a file address, at most 1000 byte spans, and bounded context, chunks and bytes.");
            }

            CodeAddressing.RequirePath(file.Path);
            // Capture mutable caller collections before the first await; the engine alone computes context windows and UTF-8 clipping.
            var spans = request.Spans.Select(x => new ByteRange { Start = x.Start, End = x.End }).ToArray();
            using var place = await admission.EnterAsync(caller.TenantId, caller.ActorId, budget);
            try
            {
                var read = await reads.PrepareAsync(new PrepareCodeRead
                {
                    Address = new() { Repository = file.Repository, RepositoryId = file.RepositoryId, Revision = file.Revision },
                }, budget.Token);
                repositoryId = read.Address!.RepositoryId;
                var route = read.Repositories.Single();
                var status = read.Address.Stale ? CodeReadStatus.Stale : CodeReadStatus.Unavailable;
                SearchExecutionGroup? group = null;
                ReplicaSelector.Lease? chosen = null;
                ReadChunksResponse? response = null;
                try
                {
                    if (!read.Address!.Stale && route.Shards.Count != 0)
                    {
                        group = new(read.Authority.TenantId, [route]);
                        // Two context lines, ten chunks and 16 KiB by default; the configured maximum caps the bytes.
                        var input = new ReadChunksRequest
                        {
                            Scope = new() { TenantId = EngineGuid.ToBytes(read.Authority.TenantId), RepositoryIds = { (ulong)route.RepositoryId } },
                            File = new()
                            {
                                Build = SearchExecutionGroup.Pin(route.RepositoryId, route.BuildId!.Value, route.Shards[0].Attempt),
                                Path = file.Path,
                            },
                            Spans = { spans },
                            Options = new()
                            {
                                ContextLines = (uint)(request.ContextLines ?? 2),
                                MaxChunks = (uint)(request.MaximumChunks ?? 10),
                                MaxBytes = (uint)Math.Min(request.MaximumBytes ?? 16 * 1024, limits.MaximumContentBytes),
                            },
                        };

                        string? exclude = null;
                        // The primary receives all remaining work; uncertain attempts keep their full debit.
                        for (var attempt = 0; attempt < 2; attempt++)
                        {
                            budget.Check();
                            chosen = selector.Acquire(group.EligibleReplicas(read), exclude);
                            if (chosen is null) break;
                            using var work = budget.AllocateRemaining(budget.MaximumWorkUnits);
                            if (work is null) break;

                            var dispatched = false;
                            try
                            {
                                using var permit = await place.EnterNodeAsync(chosen.Node.NodeId);
                                using var connection = connections.Get(chosen.Node);
                                budget.Check();
                                input.Budget = new()
                                {
                                    DeadlineMs = (uint)Math.Max(1, Math.Ceiling(budget.Remaining.TotalMilliseconds)),
                                    MaxWorkUnits = work.Units,
                                };
                                using var call = connection.Channel.Content.ReadChunksAsync(input,
                                    deadline: DateTime.UtcNow + budget.Remaining, cancellationToken: budget.Token);
                                dispatched = true;
                                response = await call.ResponseAsync;
                                Validate(input, response);
                                if (response.Execution.PartialReasons.Count == 0) work.Account(response.Execution.WorkUnits);
                                status = CodeReadStatuses.Map(response.Status);
                                break;
                            }
                            catch (RpcException) when (budget.Token.IsCancellationRequested)
                            {
                                budget.Check();
                                throw;
                            }
                            catch (RpcException error)
                            {
                                chosen.Failed(error);
                                exclude = chosen.Node.NodeId;
                                chosen.Dispose();
                                chosen = null;
                                if (!dispatched) work.Account(0);
                                if (!ReplicaSelector.IsTransportFailure(error)) throw Failure(error);
                                if (attempt == 1 || budget.RemainingWorkUnits == 0) break;
                                read = await reads.ConfirmAsync(new ConfirmCodeRead { Snapshot = read }, budget.Token);
                            }
                        }
                    }

                    read = await reads.ConfirmAsync(new ConfirmCodeRead { Snapshot = read }, budget.Token);
                    budget.Check();
                    if (chosen is not null)
                    {
                        var qualified = group!.EligibleReplicas(read).Contains(chosen.Node);
                        chosen.Succeeded(qualified);
                        if (!qualified)
                        {
                            response = null;
                            status = CodeReadStatus.Unavailable;
                        }
                    }

                    var address = read.Address!;
                    var result = response is null || status != CodeReadStatus.Found
                        ? new ReadCodeChunksResponse
                        {
                            Status = status,
                            Repository = address.Repository,
                            Path = file.Path,
                            Revision = status == CodeReadStatus.NotFound ? address.Revision : null,
                            CurrentRevision = address.CurrentRevision,
                            Execution = response is null ? null : Execution(response.Execution),
                        }
                        : Map(address, file.Path, response);
                    budget.Check();

                    count = result.Chunks.Count;
                    partial = result.Truncated || result.Execution?.PartialReasons.Count > 0;
                    outcome = partial ? GatewayReadCompletedOutcome.Partial : result.Status is CodeReadStatus.Found or CodeReadStatus.NotFound
                        ? GatewayReadCompletedOutcome.Success : GatewayReadCompletedOutcome.Unavailable;
                    return result;
                }
                finally
                {
                    chosen?.Dispose();
                }
            }
            catch (OperationCanceledException)
            {
                budget.Check();
                throw;
            }
        }
        catch (OperationCanceledException)
        {
            outcome = GatewayReadCompletedOutcome.Cancelled;
            throw;
        }
        catch (OperationFailure error) when (error.Code == FailureCode.InvalidArgument)
        {
            outcome = GatewayReadCompletedOutcome.Invalid;
            throw;
        }
        finally
        {
            events.Publish(GatewayReadCompletedKind.SourceChunks, null, true, false, SearchHistoryRecording.Disabled,
                outcome, count, Stopwatch.GetElapsedTime(started), resultCountLowerBound: partial, repositoryId: repositoryId);
        }
    }

    private static void Validate(ReadChunksRequest input, ReadChunksResponse response)
    {
        // The engine has six partial reasons, so a summary lists at most six.
        if (!Enum.IsDefined(response.Status) || response.Status == ReadStatus.Unspecified || response.Execution is not { } execution
            || execution.WorkUnits > input.Budget.MaxWorkUnits || execution.PartialReasons.Count > 6
            || execution.PartialReasons.Any(x => x == PartialReason.Unspecified || !Enum.IsDefined(x))
            || response.Chunks.Count > input.Options.MaxChunks || response.CalculateSize() > CodeReadLimits.MaximumHitBytes
            || (response.Status != ReadStatus.Found && (response.Chunks.Count != 0 || response.Truncated))) throw Invalid();

        var spans = input.Spans.Select(x => (x.Start, x.End)).Distinct().ToArray();
        ulong previousEnd = 0;
        var bytes = 0;
        foreach (var chunk in response.Chunks)
        {
            // Files are at most 32 MiB (CodeReadLimits.MaximumFileBytes).
            if (chunk.Range is not { } range || range.End < range.Start || range.Start < previousEnd || range.End > 32UL * 1024 * 1024
                || chunk.StartLine < 1 || chunk.StartLine > chunk.EndLine || chunk.Highlights.Count > input.Spans.Count) throw Invalid();

            var content = Encoding.UTF8.GetBytes(chunk.Content);
            bytes += content.Length;
            if (bytes > input.Options.MaxBytes || range.End - range.Start != (ulong)content.Length) throw Invalid();
            // A highlight is the overlap of a requested span with this chunk; a chunk cut at the byte limit clips the span.
            var overlaps = spans.Where(x => x.Start < range.End && x.End > range.Start)
                .Select(x => (Math.Max(x.Start, range.Start) - range.Start, Math.Min(x.End, range.End) - range.Start)).ToHashSet();
            (ulong Start, ulong End)? previous = null;
            foreach (var highlight in chunk.Highlights)
            {
                var current = (highlight.Start, highlight.End);
                if (highlight.End < highlight.Start || highlight.End > (ulong)content.Length
                    || (previous is { } prior && current.CompareTo(prior) <= 0)
                    || !Boundary(content, highlight.Start) || !Boundary(content, highlight.End)
                    || !overlaps.Contains(current)) throw Invalid();
                previous = current;
            }

            previousEnd = range.End;
        }
    }

    // Highlights cannot split a UTF-8 code point; checking byte boundaries does not recalculate the engine's context windows.
    // A byte of the form 10xxxxxx continues a code point.
    private static bool Boundary(byte[] bytes, ulong position) => position == (ulong)bytes.Length || (bytes[(int)position] & 0xc0) != 0x80;

    private static ReadCodeChunksResponse Map(ResolvedCodeAddress address, string path, ReadChunksResponse response) => new()
    {
        Status = CodeReadStatus.Found,
        Repository = address.Repository,
        Path = path,
        Revision = address.Revision,
        Truncated = response.Truncated,
        Chunks = response.Chunks.Select(Chunk).ToArray(),
        Execution = Execution(response.Execution),
    };

    private static CodeSearchExecution Execution(ExecutionSummary value) => new()
    {
        WorkUnits = value.WorkUnits,
        ArtifactsExamined = value.ArtifactsExamined,
        RetainedResults = value.RetainedResults,
        PartialReasons = value.PartialReasons.Select(x => (SearchPartialReason)x).ToArray(),
    };

    internal static CodeSourceChunk Chunk(SourceChunk x) => new()
    {
        Bytes = new() { Start = x.Range.Start, End = x.Range.End },
        Lines = new() { Start = x.StartLine, End = x.EndLine },
        Content = x.Content,
        Highlights = x.Highlights.Select(h => new CodeByteRange { Start = h.Start, End = h.End }).ToArray(),
        CutBefore = x.CutBefore,
        CutAfter = x.CutAfter,
    };

    private static OperationFailure Invalid() => new(FailureCode.Unavailable, "The engine returned an invalid source chunk response.");

    private static OperationFailure Failure(RpcException error) => new(error.StatusCode switch
    {
        StatusCode.ResourceExhausted => FailureCode.ResourceExhausted,
        StatusCode.DeadlineExceeded => FailureCode.DeadlineExceeded,
        StatusCode.InvalidArgument => FailureCode.InvalidArgument,
        _ => FailureCode.Unavailable,
    }, "The pinned chunk read could not complete.");
}
