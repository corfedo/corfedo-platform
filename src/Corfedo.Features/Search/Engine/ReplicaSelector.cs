using Corfedo.Contracts.Execution;
using Grpc.Core;

namespace Corfedo.Features.Search.Engine;

/// <summary>Local load and transport-failure hints never grant readiness or change Control's durable authority.</summary>
public sealed class ReplicaSelector
{
    public const int MaximumRoutes = 1024;
    public const int FailureThreshold = 3;
    public static readonly TimeSpan Suppression = TimeSpan.FromSeconds(5);
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Route> _current = new(StringComparer.Ordinal);
    private readonly HashSet<Route> _routes = [];
    private long _use;

    public ReplicaSelector(TimeProvider? clock = null) => _clock = clock ?? TimeProvider.System;

    // Planning reads a hint; selection checks it again under the same lock that reserves the half-open probe.
    public int? Load(EngineReadNode qualified)
    {
        lock (_gate)
        {
            var route = Current(qualified);
            return IsOlder(qualified) || route is not null && !Available(route) ? null : route?.Active ?? 0;
        }
    }

    public Lease? Acquire(IReadOnlyList<EngineReadNode> qualified, string? excludeNodeId = null)
    {
        lock (_gate)
        {
            EngineReadNode? selected = null;
            var minimum = int.MaxValue;
            var ties = 0;
            foreach (var node in qualified)
            {
                if (node.NodeId == excludeNodeId || IsOlder(node)) continue;
                var existing = Current(node);
                if (existing is not null && !Available(existing)) continue;
                var load = existing?.Active ?? 0;
                if (load < minimum)
                {
                    minimum = load;
                    selected = node;
                    ties = 1;
                }
                else if (load == minimum && Random.Shared.Next(++ties) == 0) selected = node;
            }

            if (selected is null) return null;
            var route = Current(selected);
            if (route is null)
            {
                _current.TryGetValue(selected.NodeId, out var previous);
                if (_routes.Count >= MaximumRoutes)
                {
                    // Preserve suppression/probes under pressure. Healthy idle hints are disposable; active calls stay charged.
                    var unused = previous is { Active: 0 } ? previous : _routes.Where(x => x.Active == 0 && x.Failures == 0).MinBy(x => x.LastUse);
                    if (unused is null) throw new OperationFailure(FailureCode.ResourceExhausted, "Gateway replica tracking is full.");
                    Retire(unused);
                }

                if (previous is not null) Retire(previous);
                route = new() { Node = selected with { } }; _routes.Add(route); _current[selected.NodeId] = route;
            }

            route.AuthorityRevision = Math.Max(route.AuthorityRevision, selected.AuthorityRevision);
            var probe = route.Failures >= FailureThreshold;
            if (probe) route.Probing = true;
            route.Active++;
            route.LastUse = ++_use;
            return new(this, route, selected with { }, route.Epoch, probe);
        }
    }

    private Route? Current(EngineReadNode node) => _current.TryGetValue(node.NodeId, out var route)
        && route.Node.Incarnation == node.Incarnation && route.Node.Endpoint == node.Endpoint ? route : null;
    private bool IsOlder(EngineReadNode node) => _current.TryGetValue(node.NodeId, out var route)
        && Current(node) is null && route.AuthorityRevision >= node.AuthorityRevision;
    private bool Available(Route route) => route.Failures < FailureThreshold
        || !route.Probing && _clock.GetElapsedTime(route.FailedAt) >= Suppression;
    private void Retire(Route route)
    {
        route.Retired = true;
        if (_current.TryGetValue(route.Node.NodeId, out var current) && ReferenceEquals(current, route)) _current.Remove(route.Node.NodeId);
        if (route.Active == 0) _routes.Remove(route);
    }
    private void Complete(Route route, long epoch, bool probe, Outcome outcome)
    {
        lock (_gate)
        {
            route.Active--;
            route.LastUse = ++_use;
            if (probe) route.Probing = false;
            if (route.Retired)
            {
                if (route.Active == 0) _routes.Remove(route);
                return;
            }
            if (outcome == Outcome.TransportFailure)
            {
                route.Failures = Math.Min(FailureThreshold, route.Failures + 1);
                if (route.Failures == FailureThreshold)
                {
                    route.FailedAt = _clock.GetTimestamp();
                    route.Epoch++;
                }
            }
            // A success predating an open circuit cannot clear it; current PostgreSQL qualification is required even for the probe.
            else if (outcome == Outcome.QualifiedSuccess && route.Epoch == epoch) route.Failures = 0;
        }
    }

    public static bool IsTransportFailure(Exception error) => error is RpcException { StatusCode: StatusCode.Unavailable };

    internal enum Outcome { Neutral, QualifiedSuccess, TransportFailure }
    internal sealed class Route
    {
        public required EngineReadNode Node { get; init; }
        public long AuthorityRevision;
        public int Active;
        public int Failures;
        public long FailedAt;
        public long Epoch;
        public long LastUse;
        public bool Probing;
        public bool Retired;
    }
    public sealed class Lease : IDisposable
    {
        private ReplicaSelector? _owner;
        private readonly Route _route;
        private readonly long _epoch;
        private readonly bool _probe;
        public EngineReadNode Node { get; }
        // The lease is the half-open probe of a suppressed node; no other call selects the node until it ends.
        internal bool Probe => _probe;
        internal Lease(ReplicaSelector owner, Route route, EngineReadNode node, long epoch, bool probe)
        {
            _owner = owner;
            _route = route;
            Node = node;
            _epoch = epoch;
            _probe = probe;
        }
        public void Succeeded(bool currentlyQualified) => Finish(currentlyQualified ? Outcome.QualifiedSuccess : Outcome.Neutral);
        public void Failed(Exception error) => Finish(IsTransportFailure(error) ? Outcome.TransportFailure : Outcome.Neutral);
        public void Dispose() => Finish(Outcome.Neutral);
        private void Finish(Outcome outcome) => Interlocked.Exchange(ref _owner, null)?.Complete(_route, _epoch, _probe, outcome);
    }
}
