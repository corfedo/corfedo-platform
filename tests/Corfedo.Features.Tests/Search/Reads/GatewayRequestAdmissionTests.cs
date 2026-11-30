using Corfedo.Contracts.Execution;
using Corfedo.Features.Search.Reads;

namespace Corfedo.Features.Tests.Search.Reads;

[Trait("Category", "Unit")]
public sealed class GatewayRequestAdmissionTests
{
    private static ReadExecutionOptions Limits => new()
    {
        ActiveRequests = 4, QueuedRequests = 4, ActivePerTenant = 2, QueuedPerTenant = 2,
        ActivePerActor = 1, QueuedPerActor = 1, ActivePerNode = 1, QueuedPerNode = 1
    };
    private static ReadBudget Budget(CancellationToken token = default, int? milliseconds = null) => new(new(), milliseconds, null, token);

    // One actor shares a single allowance across tenants and sessions; another actor can progress and another Gateway has independent limits.
    [Fact]
    public async Task Actor_places_are_shared_across_tenants_but_not_gateway_instances()
    {
        var gate = new ReadAdmission(Limits); var tenant = Guid.NewGuid(); var actor = Guid.NewGuid();
        using var budget = Budget(TestContext.Current.CancellationToken); using var queuedBudget = Budget(TestContext.Current.CancellationToken);
        using var first = await gate.EnterAsync(tenant, actor, budget);
        var queued = gate.EnterAsync(Guid.NewGuid(), actor, queuedBudget); Assert.False(queued.IsCompleted);
        var refused = await Assert.ThrowsAsync<OperationFailure>(() => gate.EnterAsync(tenant, actor, budget));
        Assert.Equal((FailureCode.ResourceExhausted, "Too many of your reads are running at once; retry when some finish."), (refused.Code, refused.Message));
        using var otherActor = await gate.EnterAsync(tenant, Guid.NewGuid(), budget);
        using var otherGateway = await new ReadAdmission(Limits).EnterAsync(tenant, actor, budget);
        first.Dispose();
        using var admitted = await queued.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.True(queuedBudget.Remaining < queuedBudget.Duration);
    }

    // The tally lane counts its places apart from the read lane: reads that fill an actor's places leave the actor's tallies room, and
    // the lane's defaults give an actor two running tallies.
    [Fact]
    public async Task The_tally_lane_has_places_of_its_own()
    {
        var reads = new ReadAdmission(Limits with { QueuedPerActor = 0 }); var tallies = new TallyAdmission(new());
        var tenant = Guid.NewGuid(); var actor = Guid.NewGuid(); using var budget = Budget(TestContext.Current.CancellationToken);
        using var read = await reads.EnterAsync(tenant, actor, budget);
        Assert.Equal(FailureCode.ResourceExhausted, (await Assert.ThrowsAsync<OperationFailure>(() => reads.EnterAsync(tenant, actor, budget))).Code);
        using var first = await tallies.EnterAsync(tenant, actor, budget);
        using var second = await tallies.EnterAsync(tenant, actor, budget);
        var queued = tallies.EnterAsync(tenant, actor, budget); Assert.False(queued.IsCompleted);
        first.Dispose(); using var admitted = await queued.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Throws<InvalidOperationException>(new TallyAdmissionOptions { ActivePerActor = 17 }.Validate);
    }

    // A full tenant queue rejects another actor without consuming another tenant's places; releasing the owner admits the queued request.
    [Fact]
    public async Task Tenant_active_and_queued_limits_are_atomic()
    {
        var gate = new ReadAdmission(Limits with { ActivePerTenant = 1, QueuedPerTenant = 1 });
        var tenant = Guid.NewGuid(); using var budget = Budget(TestContext.Current.CancellationToken);
        using var first = await gate.EnterAsync(tenant, Guid.NewGuid(), budget);
        var queued = gate.EnterAsync(tenant, Guid.NewGuid(), budget); Assert.False(queued.IsCompleted);
        var refused = await Assert.ThrowsAsync<OperationFailure>(() => gate.EnterAsync(tenant, Guid.NewGuid(), budget));
        Assert.Equal((FailureCode.ResourceExhausted, "Too many reads are running in this workspace; retry shortly."), (refused.Code, refused.Message));
        using var otherTenant = await gate.EnterAsync(Guid.NewGuid(), Guid.NewGuid(), budget);
        first.Dispose(); using var admitted = await queued.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    // Instance limits include all tenants; overflow is explicit and cancelling a waiter restores its queue place immediately.
    [Fact]
    public async Task Instance_overload_and_cancelled_queue_entries_do_not_leak_places()
    {
        var gate = new ReadAdmission(Limits with { ActiveRequests = 1, ActivePerTenant = 1, QueuedRequests = 1, QueuedPerTenant = 1 });
        using var budget = Budget(TestContext.Current.CancellationToken); using var cancellation = new CancellationTokenSource(); using var waitingBudget = Budget(cancellation.Token);
        using var first = await gate.EnterAsync(Guid.NewGuid(), Guid.NewGuid(), budget);
        var queued = gate.EnterAsync(Guid.NewGuid(), Guid.NewGuid(), waitingBudget); Assert.False(queued.IsCompleted);
        var refused = await Assert.ThrowsAsync<OperationFailure>(() => gate.EnterAsync(Guid.NewGuid(), Guid.NewGuid(), budget));
        Assert.Equal((FailureCode.ResourceExhausted, "The server is running too many reads; retry shortly."), (refused.Code, refused.Message));
        cancellation.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        var replacement = gate.EnterAsync(Guid.NewGuid(), Guid.NewGuid(), budget); Assert.False(replacement.IsCompleted);
        first.Dispose(); first.Dispose(); using var admitted = await replacement.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    // A waiter blocked by its actor's active request cannot stop an eligible later waiter from using a newly freed instance place.
    [Fact]
    public async Task A_busy_actor_does_not_block_eligible_waiters()
    {
        var gate = new ReadAdmission(Limits with { ActiveRequests = 2 });
        using var budget = Budget(TestContext.Current.CancellationToken); var actor = Guid.NewGuid(); var tenant = Guid.NewGuid();
        using var first = await gate.EnterAsync(tenant, actor, budget);
        using var second = await gate.EnterAsync(Guid.NewGuid(), Guid.NewGuid(), budget);
        var blocked = gate.EnterAsync(tenant, actor, budget);
        var eligible = gate.EnterAsync(Guid.NewGuid(), Guid.NewGuid(), budget);
        Assert.False(blocked.IsCompleted); Assert.False(eligible.IsCompleted);
        second.Dispose(); using var third = await eligible.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.False(blocked.IsCompleted);
        first.Dispose(); using var fourth = await blocked.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
    }

    // Waiting spends the shared request deadline; expiry returns deadline_exceeded and leaves room for a subsequent live request.
    [Fact]
    public async Task Application_queue_wait_uses_the_original_deadline()
    {
        var gate = new ReadAdmission(Limits); var tenant = Guid.NewGuid(); var actor = Guid.NewGuid();
        using var budget = Budget(TestContext.Current.CancellationToken); using var expiring = Budget(TestContext.Current.CancellationToken, milliseconds: 200);
        using var first = await gate.EnterAsync(tenant, actor, budget);
        var queued = gate.EnterAsync(tenant, actor, expiring);
        Assert.Equal(FailureCode.DeadlineExceeded, (await Assert.ThrowsAsync<OperationFailure>(() => queued.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken))).Code);
        first.Dispose(); using var subsequent = await gate.EnterAsync(tenant, actor, budget);
    }

    // Per-node active/queued RPCs are bounded across requests; cancellation and duplicate disposal restore permits without exceeding the limit.
    [Fact]
    public async Task Node_queues_are_bounded_independent_and_release_on_cancellation()
    {
        var gate = new ReadAdmission(Limits); using var budget = Budget(TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource(); using var cancellable = Budget(cancellation.Token);
        using var first = await gate.EnterAsync(Guid.NewGuid(), Guid.NewGuid(), budget);
        using var second = await gate.EnterAsync(Guid.NewGuid(), Guid.NewGuid(), cancellable);
        using var third = await gate.EnterAsync(Guid.NewGuid(), Guid.NewGuid(), budget);
        using var active = await first.EnterNodeAsync("node-a");
        var queued = second.EnterNodeAsync("node-a"); Assert.False(queued.IsCompleted);
        var refused = await Assert.ThrowsAsync<OperationFailure>(() => third.EnterNodeAsync("node-a"));
        Assert.Equal((FailureCode.ResourceExhausted, "A search node is running too many reads; retry shortly."), (refused.Code, refused.Message));
        using var otherNode = await third.EnterNodeAsync("node-b");
        cancellation.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        var replacement = third.EnterNodeAsync("node-a"); Assert.False(replacement.IsCompleted);
        active.Dispose(); active.Dispose(); using var admitted = await replacement.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        admitted.Dispose(); using var next = await first.EnterNodeAsync("node-a");
    }

    // Node admission uses the same deadline as application admission; expiry releases the node queue without granting a new RPC budget.
    [Fact]
    public async Task Node_queue_expiry_does_not_leak_a_permit()
    {
        var gate = new ReadAdmission(Limits); using var budget = Budget(TestContext.Current.CancellationToken); using var expiring = Budget(TestContext.Current.CancellationToken, milliseconds: 200);
        using var first = await gate.EnterAsync(Guid.NewGuid(), Guid.NewGuid(), budget);
        using var second = await gate.EnterAsync(Guid.NewGuid(), Guid.NewGuid(), expiring);
        using var active = await first.EnterNodeAsync("node");
        Assert.Equal(FailureCode.DeadlineExceeded, (await Assert.ThrowsAsync<OperationFailure>(() => second.EnterNodeAsync("node").WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken))).Code);
        active.Dispose(); using var next = await first.EnterNodeAsync("node");
    }

    // Grant and cancellation may win in either order; every granted lease is returned or released and later requests still reach the full capacity.
    [Fact]
    public async Task Simultaneous_grant_and_cancellation_cannot_lose_a_request_permit()
    {
        var gate = new ReadAdmission(Limits); var tenant = Guid.NewGuid(); var actor = Guid.NewGuid();
        using var budget = Budget(TestContext.Current.CancellationToken);
        for (var attempt = 0; attempt < 8; attempt++)
        {
            using var cancellation = new CancellationTokenSource(); using var waitingBudget = Budget(cancellation.Token);
            using var first = await gate.EnterAsync(tenant, actor, budget);
            var queued = gate.EnterAsync(tenant, actor, waitingBudget); Assert.False(queued.IsCompleted);
            await Task.WhenAll(Task.Run(cancellation.Cancel, TestContext.Current.CancellationToken), Task.Run(first.Dispose, TestContext.Current.CancellationToken));
            try { using var granted = await queued.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken); }
            catch (OperationCanceledException) { }
            using var next = await gate.EnterAsync(tenant, actor, budget).WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        }
    }

    // Deployments may disable waiting; busy request/node admission then refuses immediately and missing identities never receive a place.
    [Fact]
    public async Task Zero_queue_configuration_refuses_waiting_and_validates_identity()
    {
        var gate = new ReadAdmission(Limits with { QueuedRequests = 0, QueuedPerTenant = 0, QueuedPerActor = 0, QueuedPerNode = 0 });
        var tenant = Guid.NewGuid(); var actor = Guid.NewGuid(); using var budget = Budget(TestContext.Current.CancellationToken);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => gate.EnterAsync(Guid.Empty, actor, budget))).Code);
        using var first = await gate.EnterAsync(tenant, actor, budget);
        Assert.Equal(FailureCode.ResourceExhausted, (await Assert.ThrowsAsync<OperationFailure>(() => gate.EnterAsync(tenant, actor, budget))).Code);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => first.EnterNodeAsync(""))).Code);
        using var node = await first.EnterNodeAsync("node");
        Assert.Equal(FailureCode.ResourceExhausted, (await Assert.ThrowsAsync<OperationFailure>(() => first.EnterNodeAsync("node"))).Code);
    }
}
