using System.Diagnostics;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Grpc.Core;
using Corfedo.Features.Engine;
using Corfedo.Features.Search.Engine;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.History;

namespace Corfedo.Features.Search.Reads.Content;

public sealed class ReadCodeFileHandler(CodeReads reads, ICurrentActor caller, ReadExecutionOptions limits,
    ReadAdmission admission, ReplicaSelector selector, EngineConnections connections,
    GatewayReadEvents events) : IOperationHandler<ReadCodeFileRequest, ReadCodeFileResponse>
{
    public async ValueTask<ReadCodeFileResponse> Handle(ReadCodeFileRequest request, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var outcome = GatewayReadCompletedOutcome.Failed;
        var count = 0;
        long? repositoryId = null;
        try
        {
            using var budget = new ReadBudget(limits, request.DeadlineMilliseconds, null, ct);
            budget.Check();
            // 1048576 bytes (1 MiB) is CodeReadLimits.MaximumContentBytes.
            if (request.File is not { } file || request.MaximumBytes is < 1 or > 1048576
                || (request.Lines is not null && request.Bytes is not null)
                || (request.Bytes is { } range && range.End < range.Start)
                || (request.Lines is { } lines && (lines.Start < 1 || (lines.End is { } end && end < lines.Start - 1))))
            {
                throw new OperationFailure(FailureCode.InvalidArgument,
                    "A file address, either an ordered line or byte range, and a bounded file size are required.");
            }

            CodeAddressing.RequirePath(file.Path);
            // A read returns up to 256 KiB by default; the configured maximum caps any bound.
            var maximum = Math.Min(request.MaximumBytes ?? 256 * 1024, limits.MaximumContentBytes);
            using var place = await admission.EnterAsync(caller.TenantId, caller.ActorId, budget);
            try
            {
                var snapshot = await reads.PrepareAsync(new PrepareCodeRead
                {
                    Address = new() { Repository = file.Repository, RepositoryId = file.RepositoryId, Revision = file.Revision },
                }, budget.Token);
                repositoryId = snapshot.Address!.RepositoryId;
                var route = snapshot.Repositories.Single();
                var status = snapshot.Address.Stale ? CodeReadStatus.Stale : CodeReadStatus.Unavailable;
                ReadFileResponse? response = null;
                SearchExecutionGroup? group = null;
                ReplicaSelector.Lease? chosen = null;
                try
                {
                    if (!snapshot.Address.Stale && route.Shards.Count != 0)
                    {
                        group = new(snapshot.Authority.TenantId, [route]);
                        var input = new ReadFileRequest
                        {
                            Scope = new() { TenantId = EngineGuid.ToBytes(snapshot.Authority.TenantId), RepositoryIds = { (ulong)route.RepositoryId } },
                            File = new()
                            {
                                Build = SearchExecutionGroup.Pin(route.RepositoryId, route.BuildId!.Value, route.Shards[0].Attempt),
                                Path = file.Path,
                            },
                            MaxBytes = (uint)maximum,
                        };
                        if (request.Bytes is { } bytes) input.Bytes = new() { Start = bytes.Start, End = bytes.End };
                        if (request.Lines is { } selection)
                        {
                            input.Lines = selection.End is { } last ? new() { Start = selection.Start, End = last } : new() { Start = selection.Start };
                        }

                        string? exclude = null;
                        // ReadFile has no engine work meter. Its byte bound, two-attempt ceiling and shared deadline bound the operation.
                        for (var attempt = 0; attempt < 2; attempt++)
                        {
                            budget.Check();
                            chosen = selector.Acquire(group.EligibleReplicas(snapshot), exclude);
                            if (chosen is null) break;
                            try
                            {
                                using var permit = await place.EnterNodeAsync(chosen.Node.NodeId);
                                using var connection = connections.Get(chosen.Node);
                                budget.Check();
                                using var call = connection.Channel.Content.ReadFileAsync(input,
                                    deadline: DateTime.UtcNow + budget.Remaining, cancellationToken: budget.Token);
                                response = await call.ResponseAsync;
                                Validate(input, response);
                                if (response.Status == ReadStatus.InvalidReference)
                                {
                                    throw new OperationFailure(FailureCode.InvalidArgument, "The requested range lies outside the file.");
                                }

                                status = CodeReadStatuses.Map(response.Status);
                                break;
                            }
                            catch (RpcException) when (budget.Token.IsCancellationRequested)
                            {
                                // Translate transport cancellation through the shared budget so local and gRPC callers observe the same cause.
                                budget.Check();
                                throw;
                            }
                            catch (RpcException error)
                            {
                                chosen.Failed(error);
                                exclude = chosen.Node.NodeId;
                                chosen.Dispose();
                                chosen = null;
                                if (!ReplicaSelector.IsTransportFailure(error)) throw Failure(error);
                                if (attempt == 1) break;
                                // Reauthorize strictly before the sole failover. A continuation's historical scope never grants content access.
                                snapshot = await reads.ConfirmAsync(new ConfirmCodeRead { Snapshot = snapshot }, budget.Token);
                            }
                        }
                    }

                    var confirmed = await reads.ConfirmAsync(new ConfirmCodeRead { Snapshot = snapshot }, budget.Token);
                    budget.Check();
                    if (chosen is not null)
                    {
                        var qualified = group!.EligibleReplicas(confirmed).Contains(chosen.Node);
                        chosen.Succeeded(qualified);
                        if (!qualified)
                        {
                            response = null;
                            status = CodeReadStatus.Unavailable;
                        }
                    }

                    // Only confirmed exact data is mapped to application output. Unavailable results carry solely the caller's own address.
                    var address = confirmed.Address!;
                    var result = response is null || status != CodeReadStatus.Found
                        ? new ReadCodeFileResponse
                        {
                            Status = status,
                            RepositoryId = address.RepositoryId,
                            Repository = address.Repository,
                            Path = file.Path,
                            Revision = status == CodeReadStatus.NotFound ? address.Revision : null,
                            CurrentRevision = address.CurrentRevision,
                        }
                        : Map(address, file.Path, response);
                    count = result.Status == CodeReadStatus.Found ? 1 : 0;
                    outcome = result.Status is CodeReadStatus.Found or CodeReadStatus.NotFound ? GatewayReadCompletedOutcome.Success
                        : GatewayReadCompletedOutcome.Unavailable;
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
            events.Publish(GatewayReadCompletedKind.File, null, true, false, SearchHistoryRecording.Disabled,
                outcome, count, Stopwatch.GetElapsedTime(started), repositoryId: repositoryId);
        }
    }

    private static void Validate(ReadFileRequest input, ReadFileResponse response)
    {
        // Paths and language names are bounded at 4096 characters.
        if (!Enum.IsDefined(response.Status) || response.Status == ReadStatus.Unspecified || !input.File.Equals(response.File)
            || response.Content.Length > input.MaxBytes || response.Path.Length > 4096 || response.Language.Length > 4096)
        {
            throw new OperationFailure(FailureCode.Unavailable, "The engine returned an invalid pinned file response.");
        }

        if (response.Status == ReadStatus.Found && response.ContentOmitted)
        {
            if (response.Content.Length != 0 || response.ReturnedRange is not { Start: 0, End: 0 } || response.FileSizeBytes == 0
                || response.Path != input.File.Path || response.Truncated || response.LastLinePartial || response.LineCount != 0)
            {
                throw new OperationFailure(FailureCode.Unavailable, "The engine returned invalid metadata for a file without content.");
            }
        }
        else if (response.Status == ReadStatus.Found)
        {
            var content = response.Content.Span;
            // Files are at most 32 MiB (CodeReadLimits.MaximumFileBytes).
            if (response.ReturnedRange is not { } actual || actual.End < actual.Start || actual.End > response.FileSizeBytes
                || actual.End - actual.Start != (ulong)content.Length || response.Path != input.File.Path
                || response.FileSizeBytes > 32UL * 1024 * 1024
                || (input.Bytes is { } bytes && (bytes.End > response.FileSizeBytes || actual.Start != bytes.Start
                    || actual.End != Math.Min(bytes.End, bytes.Start + input.MaxBytes) || response.Truncated != (actual.End < bytes.End)))
                || (input.RangeCase == ReadFileRequest.RangeOneofCase.None && actual.Start != 0)
                || (input.Lines is { } lines && (response.StartLine != lines.Start
                    // An untruncated line read ends at the requested end line, or at the file end when the end is absent or beyond it.
                    || (!response.Truncated && response.EndLine != Math.Min(lines.HasEnd ? lines.End : response.LineCount, response.LineCount))))
                || (input.RangeCase != ReadFileRequest.RangeOneofCase.Bytes && (response.Truncated ? actual.End >= response.FileSizeBytes
                    : input.RangeCase == ReadFileRequest.RangeOneofCase.None && actual.End != response.FileSizeBytes))
                // Every line holds at least one byte. A non-empty range spans one line more than the line breaks before its last byte;
                // an empty one none.
                || response.LineCount > response.FileSizeBytes || (response.FileSizeBytes > 0 && response.LineCount == 0)
                || response.StartLine < 1 || response.EndLine > response.LineCount
                || response.EndLine + 1 != response.StartLine + (actual.End > actual.Start ? 1 + (uint)content[..^1].Count((byte)'\n') : 0)
                || response.LastLinePartial != (actual.End > actual.Start && actual.End < response.FileSizeBytes && content[^1] != (byte)'\n'))
            {
                throw new OperationFailure(FailureCode.Unavailable, "The engine returned invalid file range metadata.");
            }
        }
        else if (response.Content.Length != 0 || response.Path.Length != 0 || response.Language.Length != 0
            || response.ReturnedRange is not null || response.FileSizeBytes != 0 || response.Truncated || response.LastLinePartial
            || response.StartLine != 0 || response.EndLine != 0 || response.LineCount != 0 || response.ContentOmitted)
        {
            throw new OperationFailure(FailureCode.Unavailable, "An unsuccessful file read cannot carry content.");
        }
    }

    private static ReadCodeFileResponse Map(ResolvedCodeAddress address, string path, ReadFileResponse response) => new()
    {
        Status = CodeReadStatus.Found,
        RepositoryId = address.RepositoryId,
        Repository = address.Repository,
        Path = path,
        Revision = address.Revision,
        Content = response.Content.ToByteArray(),
        Language = response.Language,
        Bytes = new() { Start = response.ReturnedRange.Start, End = response.ReturnedRange.End },
        Lines = new() { Start = response.StartLine, End = response.EndLine },
        LineCount = response.LineCount,
        FileSizeBytes = response.FileSizeBytes,
        Truncated = response.Truncated,
        LastLinePartial = response.LastLinePartial,
        ContentOmitted = response.ContentOmitted,
    };

    private static OperationFailure Failure(RpcException error) => new(error.StatusCode switch
    {
        StatusCode.ResourceExhausted => FailureCode.ResourceExhausted,
        StatusCode.DeadlineExceeded => FailureCode.DeadlineExceeded,
        _ => FailureCode.Unavailable,
    }, "The pinned file read could not complete.");
}
