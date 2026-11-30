using Corfedo.Contracts.Execution;
using Corfedo.Features.Search.Reads;

namespace Corfedo.Features.Tests.Search.Reads;

[Trait("Category", "Unit")]
public sealed class GatewayReadBudgetTests
{
    // Missing client limits use deployment defaults; a supplied deadline may lower or extend the default up to the deadline ceiling,
    // and supplied work may lower, but never raise, the work cap.
    [Fact]
    public void Client_requests_cannot_raise_the_deployment_budget()
    {
        var options = new ReadExecutionOptions { Deadline = TimeSpan.FromSeconds(3), MaximumDeadline = TimeSpan.FromSeconds(10), MaximumWorkUnits = 100 };
        using var defaults = new ReadBudget(options, null, null, default);
        using var raised = new ReadBudget(options, 60000, 4294967296, default);
        using var extended = new ReadBudget(options, 8000, null, default);
        using var lowered = new ReadBudget(options, 500, 25, default);
        Assert.Equal(TimeSpan.FromSeconds(3), defaults.Duration); Assert.Equal(100UL, defaults.MaximumWorkUnits);
        Assert.Equal(TimeSpan.FromSeconds(10), raised.Duration); Assert.Equal(defaults.MaximumWorkUnits, raised.MaximumWorkUnits);
        Assert.Equal(TimeSpan.FromSeconds(8), extended.Duration);
        Assert.Equal(TimeSpan.FromMilliseconds(500), lowered.Duration); Assert.Equal(25UL, lowered.MaximumWorkUnits);
        // By default a read runs 5 s and may ask for up to 15 s, which leaves the call room within the 30 s unary lifetime.
        using var longest = new ReadBudget(new(), 60000, null, default);
        Assert.Equal(TimeSpan.FromSeconds(15), longest.Duration);
    }

    // Invalid client budgets fail explicitly before admission; deployment configuration also rejects unlimited or inconsistent bounds.
    [Fact]
    public void Invalid_limits_fail_before_allocating_work()
    {
        foreach (var deadline in new[] { 0, -1, 60001 })
            Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => new ReadBudget(new(), deadline, null, default)).Code);
        foreach (var work in new[] { 0UL, 4294967297UL })
            Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => new ReadBudget(new(), null, work, default)).Code);
        ReadExecutionOptions[] invalid = [new() { ActiveRequests = 0 }, new() { ActivePerActor = 65 },
            new() { QueuedRequests = 0 }, new() { QueuedPerActor = 1025 }, new() { ActivePerNode = 0 },
            new() { QueuedPerNode = -1 }, new() { ConcurrentGroups = 17 }, new() { MaximumWorkUnits = 4294967297 },
            new() { Deadline = TimeSpan.FromSeconds(30) }, new() { MaximumDeadline = TimeSpan.FromSeconds(61) }];
        foreach (var options in invalid) Assert.Throws<InvalidOperationException>(options.Validate);
    }

    // Advancing monotonic time spends the original deadline even if wall time moves backwards; a new phase cannot renew it.
    [Fact]
    public void Wall_clock_changes_cannot_extend_the_monotonic_deadline()
    {
        var clock = new MonotonicClock();
        using var budget = new ReadBudget(new(), null, null, default, clock);
        clock.Elapsed = TimeSpan.FromSeconds(4); clock.Utc = DateTimeOffset.MinValue;
        Assert.Equal(TimeSpan.FromSeconds(1), budget.Remaining); budget.Check();
        clock.Elapsed = TimeSpan.FromSeconds(6);
        Assert.Equal(TimeSpan.Zero, budget.Remaining);
        Assert.Equal(FailureCode.DeadlineExceeded, Assert.Throws<OperationFailure>(budget.Check).Code);
    }

    // Primary, retry and hydration allocations share one allowance; unknown consumption keeps its full debit and valid unused work is reusable once.
    [Fact]
    public void Uncertain_attempts_consume_reserved_work_and_accounted_remainders_are_reusable()
    {
        using var budget = new ReadBudget(new(), null, 100, default);
        using var primary = budget.Allocate(60);
        using var retry = budget.Allocate(25);
        using var hydration = budget.Allocate(15);
        Assert.Equal(0UL, budget.RemainingWorkUnits);
        primary.Dispose(); // A lost reply has no trustworthy summary.
        Assert.Equal(FailureCode.ResourceExhausted, Assert.Throws<OperationFailure>(() => budget.Allocate(1)).Code);
        retry.Account(10); hydration.Account(5);
        Assert.Equal(25UL, budget.RemainingWorkUnits);
        Assert.Throws<InvalidOperationException>(() => retry.Account(0));
        using var replay = budget.Allocate(25); replay.Account(25);
        Assert.Equal(0UL, budget.RemainingWorkUnits);
    }

    // An impossible engine summary is rejected without returning any allowance; disposing an allocation cannot credit it twice.
    [Fact]
    public void Invalid_summaries_cannot_mint_work()
    {
        using var budget = new ReadBudget(new(), null, 10, default);
        using var allocation = budget.Allocate(10);
        Assert.Equal(FailureCode.Internal, Assert.Throws<OperationFailure>(() => allocation.Account(11)).Code);
        allocation.Dispose(); allocation.Dispose();
        Assert.Equal(0UL, budget.RemainingWorkUnits);
        Assert.Throws<InvalidOperationException>(() => allocation.Account(0));
    }

    // Concurrent dispatch reservations cannot overspend the shared allowance; five of eight ten-unit attempts fit fifty units.
    [Fact]
    public async Task Parallel_allocations_preserve_the_total_bound()
    {
        using var budget = new ReadBudget(new(), null, 50, default);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            try { using var allocation = budget.Allocate(10); return true; }
            catch (OperationFailure error) when (error.Code == FailureCode.ResourceExhausted) { return false; }
        })));
        Assert.Equal(5, results.Count(x => x)); Assert.Equal(0UL, budget.RemainingWorkUnits);
    }

    // Caller cancellation remains cancellation, with its original token, rather than an empty result or a server-deadline failure.
    [Fact]
    public void Caller_cancellation_is_distinct_from_deadline_expiry()
    {
        using var caller = new CancellationTokenSource();
        using var budget = new ReadBudget(new(), null, null, caller.Token);
        caller.Cancel();
        Assert.True(budget.Token.IsCancellationRequested);
        Assert.Equal(caller.Token, Assert.Throws<OperationCanceledException>(budget.Check).CancellationToken);
    }

    private sealed class MonotonicClock : TimeProvider
    {
        public TimeSpan Elapsed { get; set; }
        public DateTimeOffset Utc { get; set; } = DateTimeOffset.UtcNow;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
        public override DateTimeOffset GetUtcNow() => Utc;
    }
}
