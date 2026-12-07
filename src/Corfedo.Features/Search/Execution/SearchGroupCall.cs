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

/// <summary>
/// One fixed group's engine call: the primary and an optional transport failover share reserved work, the request deadline and node
/// admission. Search keeps the answering replica's lease and the work until the page is validated and the read confirmed; the module
/// ranking rounds (SearchGroupCall.Ranking.cs) settle both when the answer is validated. The primary attempt selects among the group's
/// eligible replicas, except that a rank call's primary goes to the node that last answered the group in the rounds while that node is
/// still eligible and the selector leases it; a failover selects another replica.
/// </summary>
public sealed partial class SearchGroupCall(EngineSearchCall engine, ReplicaSelector selector, CodeReads reads)
{
    // A supplied ranking (present, possibly empty) is the group's ranking from the module ranking rounds, which only a request in the
    // rounds mode sends; without one the group's prepared request is sent, and a node in the rounds mode ranks the pinned builds itself.
    // A page that does not state that it used the supplied ranking, as from a node that ignores it, is an inconsistent answer: it never
    // reaches the merge and the call fails as Rejected.
    public async Task<SearchGroupCallResult> ExecuteAsync(SearchGroupWork work, PreparedCodeRead snapshot, ReadBudget budget,
        ReadAdmission.RequestLease admission, ReadBudget.WorkAllocation primaryWork, ByteString? searchAfter, ModuleRanking? ranking)
    {
        var call = await CallAsync<SearchPage>(work, snapshot, budget, admission, primaryWork, async (node, limit, deadline, dispatched, cancellationToken) =>
        {
            var response = ranking is null
                ? await work.Request.SendAsync(engine, node, limit, searchAfter, deadline, dispatched, cancellationToken)
                : await engine.ExecuteAsync(node, work.Ranking.Search(limit, searchAfter, ranking), deadline, dispatched, cancellationToken);
            return response.ResultCase switch
            {
                SearchResponse.ResultOneofCase.Page when ranking is not null && response.Page.ModuleRanking != ModuleRankingSource.Supplied =>
                    new() { Execution = response.Page.Execution },
                SearchResponse.ResultOneofCase.Page => new() { Answer = response.Page, Execution = response.Page.Execution },
                SearchResponse.ResultOneofCase.MissingBuilds => new() { MissingBuilds = true },
                SearchResponse.ResultOneofCase.InvalidQuery => new() { InvalidQuery = response.InvalidQuery },
                SearchResponse.ResultOneofCase.NoProgress => new() { NoProgress = response.NoProgress },
                _ => new()
            };
        });
        // Selection success waits for the operation's final authority confirmation. Work credit waits for full page validation by the merger.
        return call.Answer is { } page
            ? new(work, page, call.TakeWork(), call.TakeRoute()) { Attempts = call.Attempts, RefreshedAuthority = call.RefreshedAuthority }
            : new(work, call.Failure)
            {
                TransportFailure = call.TransportFailure, NodeId = call.NodeId, PartialReasons = call.PartialReasons,
                InvalidQuery = call.InvalidQuery, Attempts = call.Attempts, RefreshedAuthority = call.RefreshedAuthority
            };
    }

    // The primary attempt and at most one failover. The answer of an attempt that succeeds owns its work allocation and replica lease.
    // The primary goes to the preferred node when it is an eligible replica and the selector leases it; the failover never prefers one.
    private async Task<GroupAttempt<T>> CallAsync<T>(SearchGroupWork work, PreparedCodeRead snapshot, ReadBudget budget,
        ReadAdmission.RequestLease admission, ReadBudget.WorkAllocation primaryWork, Send<T> send, EngineReadNode? preferred = null) where T : class
    {
        ReadBudget.WorkAllocation? primary = primaryWork;
        ReadBudget.WorkAllocation? retry = null;
        GroupAttempt<T>? first = null;
        try
        {
            var allocation = primary;
            primary = null;
            var clock = work.Diagnostics ? new SearchAttemptClock() : null;
            first = await AttemptAsync(allocation, snapshot, null, preferred, clock);
            if (clock is not null) first.Attempts = [clock.Finish(first.Failure, first.Execution)];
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
            var second = await AttemptAsync(allocation, refreshed, first.NodeId, null, clock);
            if (clock is not null) second.Attempts = [.. first.Attempts, clock.Finish(second.Failure, second.Execution)];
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
        async Task<GroupAttempt<T>> AttemptAsync(ReadBudget.WorkAllocation allocation, PreparedCodeRead current, string? exclude,
            EngineReadNode? prefer, SearchAttemptClock? clock)
        {
            ReplicaSelector.Lease? route = null;
            var dispatched = false;
            try
            {
                budget.Check();
                var replicas = work.Replicas(current);
                // The preferred node takes the attempt when the current read still qualifies it and the selector leases it, with the read's
                // entry for the node, which carries its current authority revision; otherwise the attempt selects among the replicas.
                route = (prefer is not null && replicas.FirstOrDefault(prefer.Equals) is { } node ? selector.Acquire([node]) : null)
                    ?? selector.Acquire(replicas, exclude);
                if (route is null)
                {
                    allocation.Account(0);
                    return new(SearchCallFailure.Unavailable);
                }
                clock?.Queueing(route.Node.NodeId);
                using var permit = await admission.EnterNodeAsync(route.Node.NodeId);
                clock?.Admitted();
                budget.Check();
                // The engine's step deadline ends before the call's, so a step that stops at it returns its answer before the call ends.
                if (EngineStepDeadline.Milliseconds(budget.Remaining) is not { } deadline)
                {
                    allocation.Account(0);
                    return new(SearchCallFailure.Deadline);
                }
                var limit = new ExecutionBudget { DeadlineMs = deadline, MaxWorkUnits = allocation.Units };
                clock?.Sending();
                var answer = await send(route.Node, limit, DateTime.UtcNow + budget.Remaining,
                    () => { dispatched = true; clock?.Dispatched(); }, budget.Token);
                clock?.Responded();
                if (answer.MissingBuilds)
                {
                    // The engine checks what the request pins before starting metered execution.
                    allocation.Account(0);
                    return new(SearchCallFailure.Unavailable) { TransportFailure = true, NodeId = route.Node.NodeId };
                }
                if (answer.InvalidQuery is { } invalid)
                {
                    // Every node gives the same answer for the query and does no work for it.
                    allocation.Account(0);
                    return new(SearchCallFailure.Rejected) { InvalidQuery = invalid.Reason };
                }
                if (answer.NoProgress is { } stop && NotSearched(stop, allocation) is { } failure)
                {
                    // A step that stopped without progress keeps its full debit; the group has no answer.
                    allocation.Dispose();
                    route.Dispose();
                    return new(failure) { PartialReasons = [.. stop.Execution.PartialReasons] };
                }
                if (answer.Answer is null || answer.Execution is null || answer.Execution.WorkUnits > allocation.Units)
                {
                    allocation.Dispose();
                    route.Dispose();
                    return new(SearchCallFailure.Rejected);
                }
                var result = new GroupAttempt<T>(answer.Answer, answer.Execution, allocation, route);
                route = null;
                return result;
            }
            catch (RpcException error) when (!budget.Token.IsCancellationRequested)
            {
                var nodeId = route?.Node.NodeId;
                route?.Failed(error);
                if (dispatched) allocation.Dispose();
                else allocation.Account(0);
                return new(Failure(error.StatusCode))
                {
                    TransportFailure = ReplicaSelector.IsTransportFailure(error), NodeId = nodeId,
                    RequestRejected = dispatched && error.StatusCode == StatusCode.InvalidArgument
                };
            }
            catch (OperationFailure error) when (error.Code is FailureCode.Unavailable or FailureCode.Unauthenticated or FailureCode.ResourceExhausted)
            {
                if (dispatched) allocation.Dispose();
                else allocation.Account(0);
                return new(error.Code == FailureCode.ResourceExhausted ? SearchCallFailure.ResourceLimit : SearchCallFailure.Unavailable);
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

    // Sends one attempt's request with the attempt's budget and deadline and reads the engine's answer.
    private delegate Task<EngineAnswer<T>> Send<T>(EngineReadNode node, ExecutionBudget limit, DateTime deadline, Action dispatched,
        CancellationToken cancellationToken) where T : class;

    // The cases every answer of a group call has: the answer with its execution summary, missing builds, a query the engine does not run
    // and a step without progress. An answer without a value is rejected.
    private readonly record struct EngineAnswer<T> where T : class
    {
        public T? Answer { get; init; }
        public ExecutionSummary? Execution { get; init; }
        public bool MissingBuilds { get; init; }
        public InvalidQuery? InvalidQuery { get; init; }
        public NoSearchProgress? NoProgress { get; init; }
    }

    // One call's outcome: the answer, which owns its work allocation and replica lease until the caller takes them, or the failure.
    private sealed class GroupAttempt<T> : IDisposable where T : class
    {
        private ReadBudget.WorkAllocation? _work;
        private ReplicaSelector.Lease? _route;
        public T? Answer { get; }
        public ExecutionSummary? Execution { get; }
        public SearchCallFailure Failure { get; }
        public bool TransportFailure { get; init; }
        public string? NodeId { get; init; }
        // The request reached the node and the node rejected it as invalid (INVALID_ARGUMENT). An INVALID_ARGUMENT raised before the
        // request was dispatched and an answer the gateway rejects are not one.
        public bool RequestRejected { get; init; }
        public IReadOnlyList<PartialReason> PartialReasons { get; init; } = [];
        public QueryError? InvalidQuery { get; init; }
        public IReadOnlyList<SearchAttemptDiagnostics> Attempts { get; set; } = [];
        public PreparedCodeRead? RefreshedAuthority { get; set; }

        public GroupAttempt(SearchCallFailure failure) => Failure = failure;
        public GroupAttempt(T answer, ExecutionSummary execution, ReadBudget.WorkAllocation work, ReplicaSelector.Lease route)
        {
            Answer = answer;
            Execution = execution;
            _work = work;
            _route = route;
        }

        public ReadBudget.WorkAllocation TakeWork() => Interlocked.Exchange(ref _work, null) ?? throw new InvalidOperationException("The call has no work allocation.");
        public ReplicaSelector.Lease TakeRoute() => Interlocked.Exchange(ref _route, null) ?? throw new InvalidOperationException("The call has no replica lease.");
        public void Dispose()
        {
            Interlocked.Exchange(ref _work, null)?.Dispose();
            Interlocked.Exchange(ref _route, null)?.Dispose();
        }
    }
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
