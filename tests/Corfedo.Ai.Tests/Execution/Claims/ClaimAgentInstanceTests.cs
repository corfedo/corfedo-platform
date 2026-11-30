using Corfedo.Ai.Execution.Claims;
using Corfedo.Ai.Runs;
using Corfedo.Data.Entities.Ai;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Ai.Tests.Execution.Claims;

[Trait("Category", "Integration")]
public sealed class ClaimAgentInstanceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The start makes the root due in its transaction and the executor claims it with no message; while it is held a second claim finds
    // nothing, and after the run ended neither a claim nor the first claim's stale lease starts a second attempt or terminal event.
    [Fact]
    public async Task A_due_instance_runs_once_without_a_message()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ScriptedModel().Hold(release.Task);
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var started = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile);
        var run = started.RunId!.Value;
        var instance = await ExecutionTestHost.RootAsync(fixture);
        await model.HeldCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        var source = ExecutionTestHost.Source(host);
        var operations = host.Services.GetRequiredService<LeaseOperations>();
        var held = await ExecutionTestHost.LeaseAsync(host, instance);
        // Claiming does not clear the due time, so a lost holder's instance stays claimable.
        Assert.NotNull(held.DueAt);
        Assert.Null(await operations.ClaimAsync(source, instance, Ct));
        release.SetResult();
        await ExecutionTestHost.UntilEndedAsync(fixture, run);
        Assert.Null(await operations.ClaimAsync(source, instance, Ct));
        var stale = new Lease<Guid>(source, instance, held.Owner!.Value, held.Epoch);
        Assert.Null(await ExecutionTestHost.System(host, new ClaimAgentInstance { TenantId = fixture.Tenant, Lease = stale }));

        await using (var db = fixture.TenantDb())
        {
            Assert.Equal(1, await db.AgentInstanceAttempts.CountAsync(Ct));
            Assert.Equal(1L, (await db.AgentInstanceAttempts.SingleAsync(Ct)).ExecutionVersion);
            Assert.Single(await db.AgentStreamEvents.Where(x => x.Kind == AgentEventKind.RunCompleted).ToListAsync(Ct));
            Assert.Single(await db.AgentStreamEvents.Where(x => x.Kind == AgentEventKind.AttemptStarted).ToListAsync(Ct));
        }
        Assert.Null((await ExecutionTestHost.LeaseAsync(host, instance)).DueAt);
        Assert.Single(model.Requests);
        await using (var db = fixture.SystemDb())
            Assert.Equal(0, await db.Database.SqlQueryRaw<int>("""
                SELECT count(*)::int AS "Value" FROM work.jobs WHERE definition LIKE 'events.%'
                """).SingleAsync(Ct));
    }

    // A run transition locks the run and then the instance while claims of the instance race it. A claim locks only the instance, and its
    // first guarded transaction locks the run before the instance, so no round waits in a cycle.
    [Fact]
    public async Task Run_transitions_contending_with_claims_commit_without_deadlock()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        var instance = await ExecutionTestHost.RootAsync(fixture);
        var work = host.Services.GetRequiredService<AgentRunWork>();
        var claimed = 0;
        for (var round = 0; round < 40; round++)
        {
            await ExecutionTestHost.ExpireLeaseAsync(host, instance);
            await using (var db = fixture.TenantDb())
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE ai.agent_instances SET \"ConsecutiveRecoveries\" = 0 WHERE \"AgentInstanceId\" = {instance}", Ct);
            var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var transition = Task.Run(async () =>
            {
                await using var db = fixture.TenantDb();
                await using var transaction = await RunTransitions.BeginAsync(db, ExecutionTestHost.Fast.TransactionTimeout, Ct);
                await RunTransitions.LockRunAsync(db, fixture.Tenant, run, Ct);
                locked.SetResult();
                // Some claims lock the instance first and some find it locked by the transition.
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(0, 15)), Ct);
                await work.ScheduleAsync(db, instance, Due.Now, Ct);
                await Task.Delay(TimeSpan.FromMilliseconds(20), Ct);
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE ai.agent_instances SET \"CompletedAt\" = NULL WHERE \"AgentInstanceId\" = {instance}", Ct);
                await transaction.CommitAsync(Ct);
            }, Ct);
            await locked.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            var claim = ExecutionTestHost.ClaimAsync(host, fixture, instance);
            await Task.WhenAll(transition, claim);
            if (await claim is not null) claimed++;
        }
        Assert.InRange(claimed, 1, 39);
    }
}
