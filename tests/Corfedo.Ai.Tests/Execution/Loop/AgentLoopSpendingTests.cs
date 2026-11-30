using Corfedo.Ai.Prompts;
using Corfedo.Ai.Spending;
using Corfedo.Contracts.Ai;
using Corfedo.Data.Entities.Ai;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Tests.Execution.Loop;

[Trait("Category", "Integration")]
public sealed class AgentLoopSpendingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // At $1 per million tokens: the tool step (100 input, 10 output) costs 0.00011 and the answer (100, 20) 0.00012.
    [Fact]
    public async Task Priced_calls_settle_once_into_the_run_and_the_monthly_spend()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture, price: 1m);
        var model = new ScriptedModel().Call((CoreTools.SearchCode, new() { ["query"] = "x" })).Answer("Done.");
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using var db = fixture.TenantDb();
        var calls = await db.ModelCalls.OrderBy(x => x.AdmittedAt).ToListAsync(Ct);
        Assert.Equal([(0.00011m, CostSource.Priced), (0.00012m, CostSource.Priced)], calls.Select(x => (x.Cost!.Value, x.CostSource!.Value)));
        Assert.All(calls, call => Assert.Equal(ModelCallState.Settled, call.State));
        var stored = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((AgentRunOutcome.Completed, 0.00023m, 0m), (stored.Outcome, stored.CostCommitted, stored.CostReserved));
        await AssertSpendAsync(fixture, 0.00023m);
    }

    [Fact]
    public async Task A_run_crossing_its_monthly_limit_stops_before_its_next_call()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture, price: 1m);
        await using (var db = fixture.TenantDb())
        {
            db.AiTenantSettings.Add(new() { TenantId = fixture.Tenant, ActorMonthlyLimit = 0.0001m });
            await db.SaveChangesAsync(Ct);
        }
        var model = new ScriptedModel().Call((CoreTools.SearchCode, new() { ["query"] = "x" })).Answer("Never asked.");
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        Assert.Single(model.Requests);
        await using var check = fixture.TenantDb();
        Assert.Equal(AgentRunOutcome.LimitReached, (await check.AgentRuns.SingleAsync(Ct)).Outcome);
        Assert.Equal(AgentInstanceState.Failed, (await check.AgentInstances.SingleAsync(Ct)).State);
        Assert.Equal(1, await check.ModelCalls.CountAsync(Ct));
        await AssertSpendAsync(fixture, 0.00011m);
    }

    // Both runs admit their first call under the limit; once those settle, neither admits another, so the overshoot is the cost of the
    // calls that were in flight.
    [Fact]
    public async Task Concurrent_runs_overshoot_a_monthly_limit_by_no_more_than_their_in_flight_calls()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture, price: 1m);
        await using (var db = fixture.TenantDb())
        {
            db.AiTenantSettings.Add(new() { TenantId = fixture.Tenant, TenantMonthlyLimit = 0.0001m });
            await db.SaveChangesAsync(Ct);
        }
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ScriptedModel().Call(release.Task, (CoreTools.SearchCode, new() { ["query"] = "x" }))
            .Call(release.Task, (CoreTools.SearchCode, new() { ["query"] = "y" }));
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var first = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        var second = (await ExecutionTestHost.Invoke(host, new StartAgentRunRequest
            { ClientMessageId = Guid.NewGuid(), Text = "And the shards?", ProfileId = seeded.Profile }, fixture.Authority)).RunId!.Value;
        await Eventual.UntilAsync(() => Task.FromResult(model.Requests.Count == 2), "both calls in flight", TimeSpan.FromSeconds(30));
        release.SetResult();
        await ExecutionTestHost.UntilEndedAsync(fixture, first);
        await ExecutionTestHost.UntilEndedAsync(fixture, second);

        Assert.Equal(2, model.Requests.Count);
        await using var check = fixture.TenantDb();
        Assert.All(await check.AgentRuns.ToListAsync(Ct), run => Assert.Equal((AgentRunOutcome.LimitReached, 1), (run.Outcome, run.ModelCallsAdmitted)));
        await AssertSpendAsync(fixture, 0.00022m);
    }

    [Fact]
    public async Task A_cost_cap_below_the_first_estimate_ends_the_run_without_a_provider_request()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture, price: 1m, costCap: 0.0001m);
        var model = new ScriptedModel().Answer("Never asked.");
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        Assert.Empty(model.Requests);
        await using var db = fixture.TenantDb();
        var stored = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((AgentRunOutcome.CostCapReached, 0, 0m, 0m), (stored.Outcome, stored.ModelCallsAdmitted, stored.CostCommitted, stored.CostReserved));
        Assert.Equal(0, await db.ModelCalls.CountAsync(Ct));
    }

    [Fact]
    public async Task Unreported_usage_stays_unknown_and_is_charged_at_the_estimate()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture, price: 1m);
        var model = new ScriptedModel().Answer("Done.", reported: false);
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using var db = fixture.TenantDb();
        var call = await db.ModelCalls.SingleAsync(Ct);
        Assert.Equal((ModelCallState.Settled, (long?)null, (long?)null, (decimal?)null, (CostSource?)null),
            (call.State, call.InputTokens, call.OutputTokens, call.Cost, call.CostSource));
        Assert.True(call.CostEstimate > 0);
        var stored = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((call.CostEstimate, 0m), (stored.CostCommitted, stored.CostReserved));
        await AssertSpendAsync(fixture, call.CostEstimate);
    }

    // The provider may have billed a call that never committed its step: a failed or cancelled attempt charges it at its estimate.
    [Fact]
    public async Task Calls_of_failed_and_cancelled_attempts_are_charged_at_their_estimate_with_unknown_tokens()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture, price: 1m);
        var model = new ScriptedModel().Fail(new Corfedo.Ai.Execution.Loop.AgentModelException("provider_rejected", transient: false, "Rejected.")).Hold();
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var failed = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, failed);
        var cancelled = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        await model.HeldCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await ExecutionTestHost.Invoke(host, new CancelAgentRunRequest { RunId = cancelled }, fixture.Authority);
        await ExecutionTestHost.UntilEndedAsync(fixture, cancelled);

        await using var db = fixture.TenantDb();
        var runs = await db.AgentRuns.ToDictionaryAsync(x => x.Id, Ct);
        Assert.Equal((AgentRunOutcome.Failed, AgentRunOutcome.Cancelled), (runs[failed].Outcome, runs[cancelled].Outcome));
        var calls = await db.ModelCalls.ToListAsync(Ct);
        Assert.Equal(2, calls.Count);
        foreach (var call in calls)
        {
            Assert.Equal((ModelCallState.Interrupted, (long?)null, (decimal?)null), (call.State, call.InputTokens, call.Cost));
            Assert.Equal((call.CostEstimate, 0m), (runs[call.RunId].CostCommitted, runs[call.RunId].CostReserved));
        }
        await AssertSpendAsync(fixture, calls.Sum(x => x.CostEstimate));
    }

    private static async Task AssertSpendAsync(IdentityFixture fixture, decimal amount)
    {
        await using var db = fixture.TenantDb();
        var month = SpendingLimits.Month(DateTimeOffset.UtcNow);
        Assert.Equal(amount, (await db.AiTenantMonthlySpend.SingleAsync(x => x.Month == month, Ct)).Amount);
        Assert.Equal(amount, (await db.AiActorMonthlySpend.SingleAsync(x => x.Month == month && x.ActorId == fixture.Actor, Ct)).Amount);
    }
}
