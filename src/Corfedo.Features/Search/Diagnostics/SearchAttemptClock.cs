using System.Diagnostics;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Execution;

namespace Corfedo.Features.Search.Diagnostics;

/// <summary>Timestamps of one engine attempt: node admission, connection lease and the call from dispatch to response.</summary>
internal sealed class SearchAttemptClock
{
    private long _queueing, _admitted, _sending, _leased, _dispatched, _responded;
    public string? NodeId { get; set; }

    public void Queueing(string nodeId)
    {
        NodeId = nodeId;
        _queueing = Stopwatch.GetTimestamp();
    }
    public void Admitted() => _admitted = Stopwatch.GetTimestamp();
    public void Sending() => _sending = Stopwatch.GetTimestamp();
    // A call that leases its connection itself ends the lease at dispatch.
    public void Leased() => _leased = Stopwatch.GetTimestamp();
    public void Dispatched() => _dispatched = Stopwatch.GetTimestamp();
    public void Responded() => _responded = Stopwatch.GetTimestamp();

    // A stage that started but did not finish ends now, so failed attempts report the time they spent.
    public SearchAttemptDiagnostics Finish(SearchCallFailure failure, ExecutionSummary? engine)
    {
        var now = Stopwatch.GetTimestamp();
        return new()
        {
            NodeId = NodeId, Outcome = Outcome(failure),
            GatewayQueueUs = Span(_queueing, _admitted, now),
            LeaseUs = Span(_sending, _leased != 0 ? _leased : _dispatched, now),
            CallUs = Span(_dispatched, _responded, now),
            EngineQueueUs = engine is null ? null : (long)engine.QueueUs,
            EngineComputeUs = engine is null ? null : (long)engine.ComputeUs
        };
    }

    internal static SearchAttemptOutcome Outcome(SearchCallFailure failure) => failure switch
    {
        SearchCallFailure.None => SearchAttemptOutcome.Ok,
        SearchCallFailure.Unavailable => SearchAttemptOutcome.Unavailable,
        SearchCallFailure.Rejected => SearchAttemptOutcome.Rejected,
        SearchCallFailure.ResourceLimit => SearchAttemptOutcome.ResourceLimit,
        SearchCallFailure.Deadline => SearchAttemptOutcome.Deadline,
        SearchCallFailure.Cancelled => SearchAttemptOutcome.Cancelled,
        SearchCallFailure.Unauthorized => SearchAttemptOutcome.Unauthorized,
        SearchCallFailure.EngineFailure => SearchAttemptOutcome.EngineFailure,
        SearchCallFailure.InvalidContinuation => SearchAttemptOutcome.InvalidContinuation,
        SearchCallFailure.StaleSnapshot => SearchAttemptOutcome.StaleSnapshot,
        SearchCallFailure.ScopeChanged => SearchAttemptOutcome.ScopeChanged,
        _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null)
    };

    internal static long Microseconds(long start, long end) => (long)Stopwatch.GetElapsedTime(start, end).TotalMicroseconds;
    private static long Span(long start, long end, long now) => start == 0 ? 0 : Microseconds(start, end == 0 ? now : end);
}
