using Corfedo.Contracts.Execution;
using Grpc.Core;
using Corfedo.Features.Search.Engine;

namespace Corfedo.Features.Tests.Search.Engine;

[Trait("Category", "Unit")]
public sealed class ReplicaSelectorTests
{
    // Equivalent qualified replicas spread by active work; disposing or completing each lease releases its load exactly once.
    [Fact]
    public void Selection_spreads_active_work_and_releases_every_outcome()
    {
        var selector = new ReplicaSelector(); var nodes = new[] { Node("a"), Node("b"), Node("c") };
        using var first = Assert.IsType<ReplicaSelector.Lease>(selector.Acquire(nodes));
        using var second = Assert.IsType<ReplicaSelector.Lease>(selector.Acquire(nodes));
        using var third = Assert.IsType<ReplicaSelector.Lease>(selector.Acquire(nodes));
        Assert.Equal(3, new[] { first.Node.NodeId, second.Node.NodeId, third.Node.NodeId }.Distinct().Count());
        Assert.All(nodes, node => Assert.Equal(1, selector.Load(node)));
        first.Succeeded(true); second.Failed(new OperationCanceledException()); third.Dispose(); third.Dispose();
        Assert.All(nodes, node => Assert.Equal(0, selector.Load(node)));
    }

    // Sequential ties are randomized instead of always choosing the first NodeId; exclusions prevent retrying the primary.
    [Fact]
    public void Ties_do_not_permanently_concentrate_on_one_node()
    {
        var selector = new ReplicaSelector(); var nodes = new[] { Node("a"), Node("b") }; var selected = new HashSet<string>();
        for (var i = 0; i < 64; i++)
        {
            using var lease = Assert.IsType<ReplicaSelector.Lease>(selector.Acquire(nodes)); selected.Add(lease.Node.NodeId);
        }
        Assert.Equal(2, selected.Count);
        using var alternate = Assert.IsType<ReplicaSelector.Lease>(selector.Acquire(nodes, "a")); Assert.Equal("b", alternate.Node.NodeId);
        Assert.Null(selector.Acquire([nodes[0]], "a"));
    }

    // Three classified failures suppress a route for five monotonic seconds; exactly one probe may run and a currently qualified success restores it.
    [Fact]
    public void Suppression_and_half_open_probe_are_bounded_and_exclusive()
    {
        var clock = new Clock(); var selector = new ReplicaSelector(clock); var node = Node("failed");
        Fail(selector, node); Assert.Equal(0, selector.Load(node)); Fail(selector, node); Assert.Equal(0, selector.Load(node)); Fail(selector, node);
        Assert.Null(selector.Load(node)); Assert.Null(selector.Acquire([node]));
        clock.Elapsed = ReplicaSelector.Suppression - TimeSpan.FromTicks(1); Assert.Null(selector.Acquire([node]));
        clock.Elapsed = ReplicaSelector.Suppression;
        using var probe = Assert.IsType<ReplicaSelector.Lease>(selector.Acquire([node]));
        Assert.Null(selector.Load(node)); Assert.Null(selector.Acquire([node]));
        probe.Succeeded(true); Assert.Equal(0, selector.Load(node));
        using var normal = Assert.IsType<ReplicaSelector.Lease>(selector.Acquire([node]));
    }

    // A failed probe restarts only the fixed suppression interval; a neutral/cancelled probe releases its place without reporting the node healthy.
    [Fact]
    public void Probe_failure_and_cancellation_preserve_transport_evidence()
    {
        var clock = new Clock(); var selector = new ReplicaSelector(clock); var node = Node("probe"); Suppress(selector, node);
        clock.Elapsed = ReplicaSelector.Suppression;
        using (var probe = Assert.IsType<ReplicaSelector.Lease>(selector.Acquire([node]))) probe.Failed(TransportFailure());
        Assert.Null(selector.Acquire([node])); clock.Elapsed += ReplicaSelector.Suppression;
        using (var cancelled = Assert.IsType<ReplicaSelector.Lease>(selector.Acquire([node]))) cancelled.Dispose();
        using var next = Assert.IsType<ReplicaSelector.Lease>(selector.Acquire([node]));
        Assert.Null(selector.Acquire([node])); next.Succeeded(false);
        using var stillProbe = Assert.IsType<ReplicaSelector.Lease>(selector.Acquire([node])); Assert.Null(selector.Acquire([node]));
    }

    // An in-flight success from before suppression cannot clear newer failure evidence, even when the same node remains PostgreSQL-qualified.
    [Fact]
    public void Late_success_does_not_close_a_newer_circuit()
    {
        var selector = new ReplicaSelector(); var node = Node("late");
        using var old = Assert.IsType<ReplicaSelector.Lease>(selector.Acquire([node]));
        Suppress(selector, node); old.Succeeded(true); Assert.Null(selector.Acquire([node]));
    }

    // A newer incarnation or endpoint starts with no inherited suppression; old replies and stale route input cannot replace or penalize it.
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void New_route_identity_is_independent_of_old_failures(bool changeEndpoint)
    {
        var selector = new ReplicaSelector(); var old = Node("rotated");
        using var delayed = Assert.IsType<ReplicaSelector.Lease>(selector.Acquire([old])); Suppress(selector, old);
        var current = old with { Incarnation = changeEndpoint ? old.Incarnation : Guid.NewGuid(),
            Endpoint = changeEndpoint ? "https://replacement.example" : old.Endpoint, AuthorityRevision = old.AuthorityRevision + 1 };
        using var next = Assert.IsType<ReplicaSelector.Lease>(selector.Acquire([current]));
        delayed.Failed(TransportFailure()); Assert.Equal(1, selector.Load(current));
        Assert.Null(selector.Load(old)); Assert.Null(selector.Acquire([old]));
        next.Succeeded(true); Assert.Equal(0, selector.Load(current));
    }

    // Input/authentication/budget/caller failures do not penalize a healthy route; only the explicitly classified transport status does.
    [Theory]
    [InlineData(StatusCode.InvalidArgument)] [InlineData(StatusCode.Unauthenticated)] [InlineData(StatusCode.PermissionDenied)]
    [InlineData(StatusCode.ResourceExhausted)] [InlineData(StatusCode.DeadlineExceeded)] [InlineData(StatusCode.Cancelled)] [InlineData(StatusCode.Internal)]
    public void Non_transport_failures_do_not_suppress_nodes(StatusCode status)
    {
        var selector = new ReplicaSelector(); var node = Node("healthy");
        for (var i = 0; i < 4; i++)
        {
            using var call = Assert.IsType<ReplicaSelector.Lease>(selector.Acquire([node])); call.Failed(new RpcException(new(status, "controlled")));
        }
        Assert.Equal(0, selector.Load(node));
    }

    // A bounded route table never evicts active calls or suppressed failure evidence; releasing a healthy lease makes room for another route.
    [Fact]
    public void Tracking_pressure_is_explicit_and_recovers_without_leaking_load()
    {
        var selector = new ReplicaSelector(); var leases = new List<ReplicaSelector.Lease>();
        try
        {
            for (var i = 0; i < ReplicaSelector.MaximumRoutes; i++) leases.Add(Assert.IsType<ReplicaSelector.Lease>(selector.Acquire([Node("n" + i)])));
            var extra = Node("extra");
            Assert.Equal(FailureCode.ResourceExhausted, Assert.Throws<OperationFailure>(() => selector.Acquire([extra])).Code);
            leases[0].Succeeded(true); using var admitted = Assert.IsType<ReplicaSelector.Lease>(selector.Acquire([extra]));
            Assert.Equal(1, selector.Load(extra));
        }
        finally { foreach (var lease in leases) lease.Dispose(); }
    }

    // Eight simultaneous callers at the cooldown boundary receive exactly one probe lease; cancellation releases it for a later probe.
    [Fact]
    public async Task Concurrent_half_open_admission_grants_one_probe()
    {
        var clock = new Clock(); var selector = new ReplicaSelector(clock); var node = Node("concurrent"); Suppress(selector, node);
        clock.Elapsed = ReplicaSelector.Suppression;
        var leases = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => selector.Acquire([node]))));
        var probe = Assert.Single(leases, x => x is not null); probe!.Dispose();
        using var next = Assert.IsType<ReplicaSelector.Lease>(selector.Acquire([node])); Assert.Null(selector.Acquire([node]));
    }

    // Pressure cannot erase failure evidence to send another normal call; a newly qualified incarnation can replace its idle suppressed predecessor.
    [Fact]
    public void Suppressed_entries_remain_bounded_without_bypassing_the_probe()
    {
        var selector = new ReplicaSelector(); var nodes = Enumerable.Range(0, ReplicaSelector.MaximumRoutes).Select(i => Node("failed" + i)).ToArray();
        foreach (var node in nodes) Suppress(selector, node);
        Assert.Equal(FailureCode.ResourceExhausted, Assert.Throws<OperationFailure>(() => selector.Acquire([Node("extra")])).Code);
        Assert.Null(selector.Acquire([nodes[0]]));
        var fresh = nodes[0] with { Incarnation = Guid.NewGuid(), AuthorityRevision = 2 };
        using var replacement = Assert.IsType<ReplicaSelector.Lease>(selector.Acquire([fresh]));
        Assert.Equal(1, selector.Load(fresh)); Assert.Null(selector.Acquire([nodes[0]]));
    }

    private static EngineReadNode Node(string id) => new() { NodeId = id, Incarnation = Guid.NewGuid(), Endpoint = "https://search.example",
        AuthorityRevision = 1, RevokedBefore = null };
    private static RpcException TransportFailure() => new(new(StatusCode.Unavailable, "controlled transport failure"));
    private static void Fail(ReplicaSelector selector, EngineReadNode node)
    { using var call = Assert.IsType<ReplicaSelector.Lease>(selector.Acquire([node])); call.Failed(TransportFailure()); }
    private static void Suppress(ReplicaSelector selector, EngineReadNode node)
    { for (var i = 0; i < ReplicaSelector.FailureThreshold; i++) Fail(selector, node); }
    private sealed class Clock : TimeProvider
    {
        public TimeSpan Elapsed { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
    }
}
