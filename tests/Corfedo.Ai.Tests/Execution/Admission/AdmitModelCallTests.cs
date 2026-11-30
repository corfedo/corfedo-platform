using Corfedo.Ai.Execution.Admission;
using Corfedo.Ai.Execution.Claims;
using Corfedo.Contracts.Ai;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Ai.Tests.Execution.Admission;

[Trait("Category", "Integration")]
public sealed class AdmitModelCallTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The root instance's reserved final call stays available to it: four normal calls, then the final one, then none.
    [Fact]
    public async Task Concurrent_admissions_never_exceed_the_call_budget_or_the_final_reservation()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var (claim, _) = await ClaimAsync(host, fixture, seeded.Profile, new() { ModelCallBudget = 5 });
        var decisions = await AdmitConcurrentlyAsync(host, fixture, claim, seeded.Connection, 9);
        Assert.Equal((4, 1, 4), (decisions.Count(x => x == ModelCallDecision.Normal), decisions.Count(x => x == ModelCallDecision.Final),
            decisions.Count(x => x == ModelCallDecision.FinalCallSpent)));
        await using var db = fixture.TenantDb();
        var run = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((5, 0), (run.ModelCallsAdmitted, run.FinalCallsReserved));
        Assert.False((await db.AgentInstances.SingleAsync(Ct)).FinalCallReserved);
        Assert.Equal([ModelCallKind.Final, .. Enumerable.Repeat(ModelCallKind.Normal, 4)],
            (await db.ModelCalls.Select(x => x.Kind).ToListAsync(Ct)).OrderDescending());
    }

    // At $1 per million input and output tokens, each call reserves 0.002; a cap of 0.005 admits two.
    [Fact]
    public async Task Concurrent_admissions_never_reserve_beyond_the_cost_cap()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture, price: 1m, costCap: 0.005m);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var (claim, _) = await ClaimAsync(host, fixture, seeded.Profile);
        var decisions = await AdmitConcurrentlyAsync(host, fixture, claim, seeded.Connection, 6);
        Assert.Equal((2, 4), (decisions.Count(x => x == ModelCallDecision.Normal), decisions.Count(x => x == ModelCallDecision.CostCapReached)));
        await using var db = fixture.TenantDb();
        var run = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((0.004m, 0m, 2), (run.CostReserved, run.CostCommitted, run.ModelCallsAdmitted));
        Assert.All(await db.ModelCalls.ToListAsync(Ct), call => Assert.Equal(0.002m, call.CostEstimate));
    }

    [Fact]
    public async Task A_reached_monthly_limit_stops_admission_until_an_override_raises_it()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture, price: 1m);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var (claim, _) = await ClaimAsync(host, fixture, seeded.Profile);
        await using (var db = fixture.TenantDb())
        {
            db.AiTenantSettings.Add(new() { TenantId = fixture.Tenant, ActorMonthlyLimit = 2m });
            db.AiActorMonthlySpend.Add(new() { TenantId = fixture.Tenant, ActorId = fixture.Actor, Month = Corfedo.Ai.Spending.SpendingLimits.Month(DateTimeOffset.UtcNow), Amount = 2m });
            await db.SaveChangesAsync(Ct);
        }
        Assert.Equal(ModelCallDecision.LimitReached, (await AdmitAsync(host, claim, seeded.Connection)).Decision);
        await using (var db = fixture.TenantDb())
        {
            db.AiActorSpendingLimits.Add(new() { TenantId = fixture.Tenant, ActorId = fixture.Actor, MonthlyLimit = 3m });
            await db.SaveChangesAsync(Ct);
        }
        Assert.Equal(ModelCallDecision.Normal, (await AdmitAsync(host, claim, seeded.Connection)).Decision);
        await using (var db = fixture.TenantDb())
        {
            db.AiTenantSettings.Single().TenantMonthlyLimit = 1m;
            db.AiTenantMonthlySpend.Add(new() { TenantId = fixture.Tenant, Month = Corfedo.Ai.Spending.SpendingLimits.Month(DateTimeOffset.UtcNow), Amount = 1m });
            await db.SaveChangesAsync(Ct);
        }
        Assert.Equal(ModelCallDecision.LimitReached, (await AdmitAsync(host, claim, seeded.Connection)).Decision);
        await using var check = fixture.TenantDb();
        Assert.Equal(1, (await check.AgentRuns.SingleAsync(Ct)).ModelCallsAdmitted);
    }

    private static async Task<(AgentClaim Claim, Guid Run)> ClaimAsync(IHost host, Corfedo.Testing.Identity.IdentityFixture fixture, Guid profile,
        AiRunLimits? limits = null)
    {
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, profile, limits)).RunId!.Value;
        return ((await ExecutionTestHost.ClaimAsync(host, fixture, await ExecutionTestHost.RootAsync(fixture)))!, run);
    }

    private static Task<ModelCallAdmission> AdmitAsync(IHost host, AgentClaim claim, Guid connection) =>
        ExecutionTestHost.System(host, new AdmitModelCall
        {
            Fence = claim.Fence, StepNumber = 1, Model = claim.Model, ProviderConnectionId = connection, EstimatedInputTokens = 1000, MaximumOutputTokens = 1000
        });

    // Lock waits time out as transient failures; an admission that met one is retried, as the executor's recovery would.
    private static async Task<ModelCallDecision[]> AdmitConcurrentlyAsync(IHost host, Corfedo.Testing.Identity.IdentityFixture fixture, AgentClaim claim,
        Guid connection, int count)
    {
        using var start = new Barrier(count);
        return await Task.WhenAll(Enumerable.Range(0, count).Select(_ => Task.Run(async () =>
        {
            start.SignalAndWait(Ct);
            while (true)
                try { return (await AdmitAsync(host, claim, connection)).Decision; }
                catch (Corfedo.Contracts.Execution.OperationFailure error) when (error.Code == Corfedo.Contracts.Execution.FailureCode.Unavailable) { }
        }, Ct)));
    }
}
