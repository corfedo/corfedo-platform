using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Features.Search.Diagnostics;
using Corfedo.Engine.Protocol.V1;
using Grpc.Core;
using Corfedo.Features.Search.Engine;
using Google.Protobuf;
using Corfedo.Features.Search.Reads;

namespace Corfedo.Features.Search.Execution;

public enum SearchCallFailure
{
    None, Unavailable, Rejected, ResourceLimit, Deadline, Cancelled, Unauthorized, EngineFailure,
    InvalidContinuation, StaleSnapshot, ScopeChanged
}

/// <summary>One fixed group's primary and optional transport failover share reserved work, the request deadline and node admission.</summary>
public sealed class SearchGroupCall(EngineSearchCall engine, ReplicaSelector selector, CodeReads reads)
{
    public async Task<SearchGroupCallResult> ExecuteAsync(SearchGroupWork work, PreparedCodeRead snapshot, ReadBudget budget,
        ReadAdmission.RequestLease admission, ReadBudget.WorkAllocation primaryWork, ByteString? searchAfter = null)
    {
        ReadBudget.WorkAllocation? primary = primaryWork;
        ReadBudget.WorkAllocation? retry = null;
        SearchGroupCallResult? first = null;
        try
        {
            var allocation = primary;
            primary = null;
            var clock = work.Diagnostics ? new SearchAttemptClock() : null;
            first = await AttemptAsync(allocation, snapshot, null, clock);
            if (clock is not null) first.Attempts = [clock.Finish(first.Failure, first.Page?.Execution)];
            // A missing-pin response or a classified transport failure permits a second RPC. Query rejection, a query the engine does not
            // run, a step without progress, admission pressure and cancellation never fail over.
            if (!first.TransportFailure) return first;
            retry = budget.AllocateRemaining(primaryWork.Units);
            if (retry is null) return first;
            budget.Check();
            var refreshed = await reads.ConfirmAsync(new ConfirmCodeRead { Snapshot = snapshot, AllowScopeReduction = true }, budget.Token);
            allocation = retry;
            retry = null;
            clock = work.Diagnostics ? new SearchAttemptClock() : null;
            var second = await AttemptAsync(allocation, refreshed, first.NodeId, clock);
            if (clock is not null) second.Attempts = [.. first.Attempts, clock.Finish(second.Failure, second.Page?.Execution)];
            second.RefreshedAuthority = refreshed;
            first.Dispose();
            first = null;
            return second;
        }
        catch
        {
            first?.Dispose();
            // An allocation that never reaches AttemptAsync performed no external work.
            primary?.Account(0);
            retry?.Account(0);
            throw;
        }

        // The clock is null when diagnostics were not requested, so an attempt allocates nothing for them.
        async Task<SearchGroupCallResult> AttemptAsync(ReadBudget.WorkAllocation allocation, PreparedCodeRead current, string? exclude,
            SearchAttemptClock? clock)
        {
            ReplicaSelector.Lease? route = null;
            var dispatched = false;
            try
            {
                budget.Check();
                route = selector.Acquire(work.Replicas(current), exclude);
                if (route is null)
                {
                    allocation.Account(0);
                    return new(work, SearchCallFailure.Unavailable);
                }
                clock?.Queueing(route.Node.NodeId);
                using var permit = await admission.EnterNodeAsync(route.Node.NodeId);
                clock?.Admitted();
                budget.Check();
                // The engine's step deadline ends before the call's, so a step that stops at it returns its page before the call ends.
                if (EngineStepDeadline.Milliseconds(budget.Remaining) is not { } deadline)
                {
                    allocation.Account(0);
                    return new(work, SearchCallFailure.Deadline);
                }
                var limit = new ExecutionBudget { DeadlineMs = deadline, MaxWorkUnits = allocation.Units };
                clock?.Sending();
                var response = await work.Request.SendAsync(engine, route.Node, limit, searchAfter, DateTime.UtcNow + budget.Remaining,
                    () => { dispatched = true; clock?.Dispatched(); }, budget.Token);
                clock?.Responded();
                if (response.ResultCase == SearchResponse.ResultOneofCase.MissingBuilds)
                {
                    // The engine checks what the request pins before starting metered execution.
                    allocation.Account(0);
                    return new(work, SearchCallFailure.Unavailable) { TransportFailure = true, NodeId = route.Node.NodeId };
                }
                if (response.ResultCase == SearchResponse.ResultOneofCase.InvalidQuery)
                {
                    // Every node gives the same answer for the query and does no work for it.
                    allocation.Account(0);
                    return new(work, SearchCallFailure.Rejected) { InvalidQuery = response.InvalidQuery.Reason };
                }
                if (response.ResultCase == SearchResponse.ResultOneofCase.NoProgress && NotSearched(response.NoProgress, allocation) is { } failure)
                {
                    // A step that stopped before it committed a candidate keeps its full debit; its repositories are not searched.
                    allocation.Dispose();
                    route.Dispose();
                    return new(work, failure) { PartialReasons = [.. response.NoProgress.Execution.PartialReasons] };
                }
                if (response.ResultCase != SearchResponse.ResultOneofCase.Page || response.Page.Execution is null
                    || response.Page.Execution.WorkUnits > allocation.Units)
                {
                    allocation.Dispose();
                    route.Dispose();
                    return new(work, SearchCallFailure.Rejected);
                }
                // Selection success waits for the operation's final authority confirmation. Work credit waits for full page validation by the merger.
                var result = new SearchGroupCallResult(work, response.Page, allocation, route);
                route = null;
                return result;
            }
            catch (RpcException error) when (!budget.Token.IsCancellationRequested)
            {
                var nodeId = route?.Node.NodeId;
                route?.Failed(error);
                if (dispatched) allocation.Dispose();
                else allocation.Account(0);
                return new(work, Failure(error.StatusCode)) { TransportFailure = ReplicaSelector.IsTransportFailure(error), NodeId = nodeId };
            }
            catch (OperationFailure error) when (error.Code is FailureCode.Unavailable or FailureCode.Unauthenticated or FailureCode.ResourceExhausted)
            {
                if (dispatched) allocation.Dispose();
                else allocation.Account(0);
                return new(work, error.Code == FailureCode.ResourceExhausted ? SearchCallFailure.ResourceLimit : SearchCallFailure.Unavailable);
            }
            catch
            {
                if (dispatched) allocation.Dispose();
                else allocation.Account(0);
                budget.Check();
                throw;
            }
            finally
            {
                route?.Dispose();
            }
        }
    }

    // The failure a valid no_progress answer reports for the group: its stop reason; null for an inconsistent answer.
    internal static SearchCallFailure? NotSearched(NoSearchProgress stop, ReadBudget.WorkAllocation allocation) =>
        stop.Execution is null || stop.Execution.WorkUnits > allocation.Units || !stop.Execution.PartialReasons.Contains(stop.Reason) ? null
        : stop.Reason switch
        {
            PartialReason.Deadline => SearchCallFailure.Deadline, PartialReason.WorkLimit or PartialReason.OutputTruncated => SearchCallFailure.ResourceLimit,
            PartialReason.Cancelled => SearchCallFailure.Cancelled, _ => null
        };

    internal static SearchCallFailure Failure(StatusCode status) => status switch
    {
        StatusCode.Unavailable => SearchCallFailure.Unavailable,
        StatusCode.InvalidArgument or StatusCode.FailedPrecondition or StatusCode.OutOfRange => SearchCallFailure.Rejected,
        StatusCode.ResourceExhausted => SearchCallFailure.ResourceLimit,
        StatusCode.DeadlineExceeded => SearchCallFailure.Deadline,
        StatusCode.Cancelled => SearchCallFailure.Cancelled,
        StatusCode.Unauthenticated or StatusCode.PermissionDenied => SearchCallFailure.Unauthorized,
        _ => SearchCallFailure.EngineFailure
    };
}

public sealed class SearchGroupCallResult : IDisposable
{
    private ReadBudget.WorkAllocation? _allocation;
    private ReplicaSelector.Lease? _route;
    private readonly SearchGroupWork _work;
    public SearchExecutionGroup Group => _work.Group;
    public SearchPage? Page { get; private set; }
    public SearchCallFailure Failure { get; }
    internal bool TransportFailure { get; init; }
    internal string? NodeId { get; init; }
    // The engine's partial reasons of a group that answered without progress.
    internal IReadOnlyList<PartialReason> PartialReasons { get; init; } = [];
    // Why the engine does not run the query, which ends the whole operation; null for every other answer.
    internal QueryError? InvalidQuery { get; init; }
    // Every engine attempt of this group, in order.
    internal IReadOnlyList<SearchAttemptDiagnostics> Attempts { get; set; } = [];
    public PreparedCodeRead? RefreshedAuthority { get; internal set; }

    internal SearchGroupCallResult(SearchGroupWork work, SearchCallFailure failure)
    {
        _work = work;
        Failure = failure;
    }
    internal SearchGroupCallResult(SearchGroupWork work, SearchPage page, ReadBudget.WorkAllocation allocation, ReplicaSelector.Lease route)
    {
        _work = work;
        Page = page;
        _allocation = allocation;
        _route = route;
    }

    // Call only after the merger validates the returned pins, references and execution metadata. Partial attempts keep the full conservative debit;
    // a complete execution returns its unused work.
    public void AccountValidatedPage()
    {
        var work = Interlocked.Exchange(ref _allocation, null);
        if (work is null) return;
        if (Page is { Execution.PartialReasons.Count: 0 } page)
            work.Account(page.Execution.WorkUnits);
        else work.Dispose();
        // Only the bounded merge winners survive a wave; retaining this selection lease must not retain its engine page.
        Page = null;
    }
    public void ConfirmReplica(PreparedCodeRead confirmed)
    {
        var route = Interlocked.Exchange(ref _route, null);
        route?.Succeeded(_work.Replicas(confirmed).Contains(route.Node));
    }
    public void Dispose()
    {
        Interlocked.Exchange(ref _allocation, null)?.Dispose();
        Interlocked.Exchange(ref _route, null)?.Dispose();
        Page = null;
    }
}
