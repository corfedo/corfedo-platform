using System.Diagnostics;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Runtime.Changes;
using Google.Protobuf;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Runtime.Security;
using Grpc.Core;
using Corfedo.Features.Engine;
using Corfedo.Features.Search.Engine;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.History;
using Corfedo.Features.Search.Reads;

namespace Corfedo.Features.Search.Symbols;

public sealed class ListCodeSymbolsHandler(CodeReads reads, ICurrentActor caller, ReadExecutionOptions limits,
    ReadAdmission admission, ReplicaSelector selector, EngineConnections connections, GatewayContinuationTokens tokens, ChangeFeedClock clock,
    GatewayReadEvents events) : IOperationHandler<ListCodeSymbolsRequest, ListCodeSymbolsResponse>
{
    public async ValueTask<ListCodeSymbolsResponse> Handle(ListCodeSymbolsRequest request, CancellationToken ct)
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
            if (request.File is not { } file || request.PageSize is < 1 or > CodeReadLimits.MaximumPageSize)
            {
                throw new OperationFailure(FailureCode.InvalidArgument,
                    "Symbol reads require a file address and a page size between 1 and 1000.");
            }

            CodeAddressing.RequirePath(file.Path);
            // A page holds 100 symbols by default; the configured maximum caps any size.
            var pageSize = Math.Min(request.PageSize ?? 100, limits.MaximumPageSize);
            using var place = await admission.EnterAsync(caller.TenantId, caller.ActorId, budget);
            try
            {
                clock.RequireFresh();
                ReadContinuation? previous = request.Continuation is { } token ? tokens.Validate(token, clock.DatabaseNow) : null;
                SearchExecutionGroup? group = null;
                ListSymbolsRequest? input = null;
                Guid? continued = null;
                byte[]? cursor = null;
                if (previous is not null) (continued, cursor) = ContentContinuation.Pinned(previous);

                var read = await reads.PrepareAsync(new PrepareCodeRead
                {
                    Address = new() { Repository = file.Repository, RepositoryId = file.RepositoryId, Revision = file.Revision },
                    ContinuedBuild = continued,
                }, budget.Token);
                repositoryId = read.Address!.RepositoryId;
                var hash = ContentContinuation.Hash(ReadContinuationKind.FileSymbols, read.Address, file.Revision, pageSize, path: file.Path);
                if (previous is not null) ContentContinuation.RequireMatch(previous, ReadContinuationKind.FileSymbols, hash);

                var status = read.Address.Stale ? CodeReadStatus.Stale : CodeReadStatus.Unavailable;
                var route = read.Repositories.Single();
                if (!read.Address.Stale && route.Shards.Count != 0)
                {
                    group = new(read.Authority.TenantId, [route]);
                    input = new()
                    {
                        Scope = new() { TenantId = EngineGuid.ToBytes(read.Authority.TenantId), RepositoryIds = { (ulong)route.RepositoryId } },
                        File = new()
                        {
                            Build = SearchExecutionGroup.Pin(route.RepositoryId, route.BuildId!.Value, route.Shards[0].Attempt),
                            Path = file.Path,
                        },
                        PageSize = (uint)pageSize,
                    };
                }

                if (previous is not null)
                {
                    read = read with { IsContinuation = true };
                    if (input is not null) input.Continuation = ByteString.CopyFrom(cursor);
                }

                ReplicaSelector.Lease? chosen = null;
                ListSymbolsResponse? response = null;
                try
                {
                    // The primary receives all remaining work; uncertain attempts keep their full debit.
                    string? exclude = null;
                    // The first call and one retry on another replica.
                    if (input is not null) for (var attempt = 0; attempt < 2; attempt++)
                    {
                        budget.Check();
                        chosen = selector.Acquire(group!.EligibleReplicas(read), exclude);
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
                            using var call = connection.Channel.Content.ListSymbolsAsync(input,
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
                        catch (RpcException error) when (error.StatusCode == StatusCode.FailedPrecondition && previous is not null)
                        {
                            // The engine rejects the cursor for the continued build; the client restarts from the serving build.
                            chosen.Dispose();
                            chosen = null;
                            read = read with { Address = read.Address!.AsStale() };
                            break;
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

                    string? continuation = null;
                    read = await reads.ConfirmAsync(new ConfirmCodeRead { Snapshot = read }, budget.Token);
                    budget.Check();
                    if (read.Address!.Stale)
                    {
                        response = null;
                        status = CodeReadStatus.Stale;
                    }
                    else if (chosen is not null && !group!.EligibleReplicas(read).Contains(chosen.Node))
                    {
                        response = null;
                        status = CodeReadStatus.Unavailable;
                    }

                    if (response?.HasContinuation == true)
                    {
                        continuation = tokens.Create(ContentContinuation.NextPinned(ReadContinuationKind.FileSymbols, hash, route.BuildId!.Value,
                            response.Continuation.ToByteArray(), read.AdmittedAt, previous));
                    }

                    chosen?.Succeeded(group!.EligibleReplicas(read).Contains(chosen.Node));
                    var address = read.Address!;
                    var result = response is null || status != CodeReadStatus.Found
                        ? new ListCodeSymbolsResponse
                        {
                            Status = status,
                            Repository = address.Repository,
                            Path = file.Path,
                            Revision = status == CodeReadStatus.NotFound ? address.Revision : null,
                            CurrentRevision = address.CurrentRevision,
                            Execution = response is null ? null : Execution(response.Execution),
                        }
                        : Map(address, file.Path, response, continuation);
                    budget.Check();

                    count = result.Symbols.Count;
                    partial = result.Execution?.PartialReasons.Count > 0;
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
            events.Publish(GatewayReadCompletedKind.FileSymbols, null, request.Continuation is null, false, SearchHistoryRecording.Disabled,
                outcome, count, Stopwatch.GetElapsedTime(started), resultCountLowerBound: partial, repositoryId: repositoryId);
        }
    }

    private static void Validate(ListSymbolsRequest input, ListSymbolsResponse response)
    {
        // The engine has six partial reasons, so a summary lists at most six.
        if (!Enum.IsDefined(response.Status) || response.Status == ReadStatus.Unspecified || response.Execution is not { } execution
            || execution.WorkUnits > input.Budget.MaxWorkUnits || execution.PartialReasons.Count > 6
            || execution.PartialReasons.Any(x => x == PartialReason.Unspecified || !Enum.IsDefined(x))
            || response.Symbols.Count > input.PageSize || response.CalculateSize() > CodeReadLimits.MaximumHitBytes
            || (response.HasContinuation && (response.Continuation.Length is < 1 or > CodeReadLimits.MaximumCursorBytes
                || execution.PartialReasons.Count != 0 || response.Symbols.Count == 0))
            || (response.Status != ReadStatus.Found && (response.Symbols.Count != 0 || response.HasContinuation))) throw Invalid();

        uint? previous = null;
        foreach (var symbol in response.Symbols)
        {
            // Files are at most 32 MiB (CodeReadLimits.MaximumFileBytes).
            if (symbol.Name.Length == 0 || !Enum.IsDefined(symbol.Kind) || symbol.Kind == SymbolKind.Unspecified
                || symbol.Range is not { } range || range.End < range.Start || range.End > 32UL * 1024 * 1024
                || symbol.StartLine < 1 || symbol.StartLine > symbol.EndLine
                || (symbol.HasParentOrdinal && symbol.ParentOrdinal == symbol.Ordinal)
                || previous >= symbol.Ordinal) throw Invalid();
            previous = symbol.Ordinal;
        }
    }

    private static ListCodeSymbolsResponse Map(ResolvedCodeAddress address, string path, ListSymbolsResponse response, string? continuation) => new()
    {
        Status = CodeReadStatus.Found,
        Repository = address.Repository,
        Path = path,
        Revision = address.Revision,
        Continuation = continuation,
        Symbols = response.Symbols.Select(Symbol).ToArray(),
        Execution = Execution(response.Execution),
    };

    internal static CodeSymbol Symbol(SymbolRecord x) => new()
    {
        Id = x.Ordinal,
        Name = x.Name,
        Kind = (CodeSymbolKind)x.Kind,
        Bytes = new() { Start = x.Range.Start, End = x.Range.End },
        Lines = new() { Start = x.StartLine, End = x.EndLine },
        ParentId = x.HasParentOrdinal ? x.ParentOrdinal : null,
    };

    private static CodeSearchExecution Execution(ExecutionSummary value) => new()
    {
        WorkUnits = value.WorkUnits,
        ArtifactsExamined = value.ArtifactsExamined,
        RetainedResults = value.RetainedResults,
        PartialReasons = value.PartialReasons.Select(x => (SearchPartialReason)x).ToArray(),
    };

    private static OperationFailure Invalid() => new(FailureCode.Unavailable, "The engine returned an invalid symbol page.");

    private static OperationFailure Failure(RpcException error) => new(error.StatusCode switch
    {
        StatusCode.ResourceExhausted => FailureCode.ResourceExhausted,
        StatusCode.DeadlineExceeded => FailureCode.DeadlineExceeded,
        StatusCode.InvalidArgument => FailureCode.InvalidArgument,
        _ => FailureCode.Unavailable,
    }, "The pinned symbol read could not complete.");
}
