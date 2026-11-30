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

namespace Corfedo.Features.Search.Reads.Content;

public sealed class ListCodeTreeHandler(CodeReads reads, ICurrentActor caller, ReadExecutionOptions limits,
    ReadAdmission admission, ReplicaSelector selector, EngineConnections connections, GatewayContinuationTokens tokens, ChangeFeedClock clock,
    GatewayReadEvents events) : IOperationHandler<ListCodeTreeRequest, ListCodeTreeResponse>
{
    public async ValueTask<ListCodeTreeResponse> Handle(ListCodeTreeRequest request, CancellationToken ct)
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
            if (request.Repository is not { } repository || !CodeReadPath.Valid(request.Directory, allowRoot: true)
                || request.PageSize is < 1 or > CodeReadLimits.MaximumPageSize)
            {
                throw new OperationFailure(FailureCode.InvalidArgument,
                    "Tree reads require a repository, relative directory and a page size between 1 and 1000.");
            }

            // A page holds 100 entries by default; the configured maximum caps any size.
            var pageSize = Math.Min(request.PageSize ?? 100, limits.MaximumPageSize);
            using var place = await admission.EnterAsync(caller.TenantId, caller.ActorId, budget);
            try
            {
                clock.RequireFresh();
                ReadContinuation? previous = request.Continuation is { } token ? tokens.Validate(token, clock.DatabaseNow) : null;
                SearchExecutionGroup? group = null;
                ListTreeRequest? input = null;
                Guid? continued = null;
                byte[]? cursor = null;
                if (previous is not null) (continued, cursor) = ContentContinuation.Pinned(previous);

                var read = await reads.PrepareAsync(new PrepareCodeRead { Address = repository, ContinuedBuild = continued }, budget.Token);
                repositoryId = read.Address!.RepositoryId;
                var hash = ContentContinuation.Hash(ReadContinuationKind.DirectoryTree, read.Address, repository.Revision, pageSize,
                    directory: request.Directory);
                if (previous is not null) ContentContinuation.RequireMatch(previous, ReadContinuationKind.DirectoryTree, hash);

                var status = read.Address.Stale ? CodeReadStatus.Stale : CodeReadStatus.Unavailable;
                var route = read.Repositories.Single();
                if (!read.Address.Stale && route.Shards.Count != 0)
                {
                    group = new(read.Authority.TenantId, [route]);
                    input = new()
                    {
                        Scope = new() { TenantId = EngineGuid.ToBytes(read.Authority.TenantId), RepositoryIds = { (ulong)route.RepositoryId } },
                        Build = SearchExecutionGroup.Pin(route.RepositoryId, route.BuildId!.Value, route.Shards[0].Attempt),
                        Directory = request.Directory,
                        PageSize = (uint)pageSize,
                    };
                }

                if (previous is not null)
                {
                    read = read with { IsContinuation = true };
                    if (input is not null) input.Continuation = ByteString.CopyFrom(cursor);
                }

                ReplicaSelector.Lease? chosen = null;
                ListTreeResponse? response = null;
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
                            if (input.CalculateSize() > CodeReadLimits.MaximumEngineMessageBytes)
                            {
                                throw new OperationFailure(FailureCode.ResourceExhausted,
                                    "The complete tree build exceeds the engine message limit.");
                            }

                            using var call = connection.Channel.Content.ListTreeAsync(input,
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
                        continuation = tokens.Create(ContentContinuation.NextPinned(ReadContinuationKind.DirectoryTree, hash, route.BuildId!.Value,
                            response.Continuation.ToByteArray(), read.AdmittedAt, previous));
                    }

                    chosen?.Succeeded(group!.EligibleReplicas(read).Contains(chosen.Node));
                    var address = read.Address!;
                    var result = response is null || status != CodeReadStatus.Found
                        ? new ListCodeTreeResponse
                        {
                            Status = status,
                            RepositoryId = address.RepositoryId,
                            Repository = address.Repository,
                            Revision = status == CodeReadStatus.NotFound ? address.Revision : null,
                            CurrentRevision = address.CurrentRevision,
                            Execution = response is null ? null : Execution(response.Execution),
                        }
                        : Map(address, response, continuation);
                    budget.Check();

                    count = result.Entries.Count;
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
            events.Publish(GatewayReadCompletedKind.DirectoryTree, null, request.Continuation is null, false, SearchHistoryRecording.Disabled,
                outcome, count, Stopwatch.GetElapsedTime(started), resultCountLowerBound: partial, repositoryId: repositoryId);
        }
    }

    private static void Validate(ListTreeRequest input, ListTreeResponse response)
    {
        // The engine has six partial reasons, so a summary lists at most six.
        if (!Enum.IsDefined(response.Status) || response.Status == ReadStatus.Unspecified || response.Execution is not { } execution
            || execution.WorkUnits > input.Budget.MaxWorkUnits || execution.PartialReasons.Count > 6
            || execution.PartialReasons.Any(x => x == PartialReason.Unspecified || !Enum.IsDefined(x))
            || response.Entries.Count > input.PageSize || response.CalculateSize() > CodeReadLimits.MaximumHitBytes
            || (response.HasContinuation && (response.Continuation.Length is < 1 or > CodeReadLimits.MaximumCursorBytes
                || execution.PartialReasons.Count != 0 || response.Entries.Count == 0))
            || (response.Status != ReadStatus.Found && (response.Entries.Count != 0 || response.HasContinuation))) throw Invalid();

        var prefix = input.Directory.Length == 0 ? "" : input.Directory + "/";
        // Directories come before files, each group in path order, and no file has a listed directory's path.
        byte[]? previous = null;
        var files = false;
        var directories = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in response.Entries)
        {
            // Directories have no size and files are at most 32 MiB (CodeReadLimits.MaximumFileBytes).
            if (!CodeReadPath.Valid(entry.Path) || !entry.Path.StartsWith(prefix, StringComparison.Ordinal)
                || entry.Path.Length == prefix.Length || entry.Path.AsSpan(prefix.Length).Contains('/')
                || (entry.Directory ? entry.SizeBytes != 0 : entry.SizeBytes > 32UL * 1024 * 1024))
            {
                throw Invalid();
            }

            if (entry.Directory ? files || !directories.Add(entry.Path) : directories.Contains(entry.Path)) throw Invalid();
            if (!entry.Directory && !files)
            {
                files = true;
                previous = null;
            }

            // Rust orders valid paths by UTF-8 bytes; UTF-16 ordinal ordering differs for supplementary characters.
            var path = System.Text.Encoding.UTF8.GetBytes(entry.Path);
            if (previous is not null && previous.AsSpan().SequenceCompareTo(path) >= 0) throw Invalid();
            previous = path;
        }
    }

    private static ListCodeTreeResponse Map(ResolvedCodeAddress address, ListTreeResponse response, string? continuation) => new()
    {
        Status = CodeReadStatus.Found,
        RepositoryId = address.RepositoryId,
        Repository = address.Repository,
        Revision = address.Revision,
        Continuation = continuation,
        Entries = response.Entries.Select(x => new CodeTreeEntry { Path = x.Path, Directory = x.Directory, SizeBytes = x.SizeBytes }).ToArray(),
        Execution = Execution(response.Execution),
    };

    private static CodeSearchExecution Execution(ExecutionSummary value) => new()
    {
        WorkUnits = value.WorkUnits,
        ArtifactsExamined = value.ArtifactsExamined,
        RetainedResults = value.RetainedResults,
        PartialReasons = value.PartialReasons.Select(x => (SearchPartialReason)x).ToArray(),
    };

    private static OperationFailure Invalid() => new(FailureCode.Unavailable, "The engine returned an invalid directory page.");

    private static OperationFailure Failure(RpcException error) => new(error.StatusCode switch
    {
        StatusCode.ResourceExhausted => FailureCode.ResourceExhausted,
        StatusCode.DeadlineExceeded => FailureCode.DeadlineExceeded,
        StatusCode.InvalidArgument => FailureCode.InvalidArgument,
        _ => FailureCode.Unavailable,
    }, "The pinned tree read could not complete.");
}
