using Corfedo.Contracts.Ai;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Tests.Runs;

[Trait("Category", "Integration")]
public sealed class CancelAgentRunHandlerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_queued_run_is_cancelled_at_once()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;

        var cancelled = await ExecutionTestHost.Invoke(host, new CancelAgentRunRequest { RunId = run }, fixture.Authority);
        Assert.Equal(CancelAgentRunOutcome.Cancelled, cancelled.Outcome);
        Assert.Equal(CancelAgentRunOutcome.AlreadyEnded, (await ExecutionTestHost.Invoke(host, new CancelAgentRunRequest { RunId = run }, fixture.Authority)).Outcome);
        await using var db = fixture.TenantDb();
        var ended = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((AgentRunOutcome.Cancelled, 0), (ended.Outcome, ended.FinalCallsReserved));
        Assert.Equal((true, fixture.Actor), (ended.CancellationRequestedAt is not null, ended.CancellationRequestedBy));
        Assert.Equal(AgentInstanceState.Cancelled, (await db.AgentInstances.SingleAsync(Ct)).State);
        Assert.Equal(1, await db.AuditEvents.CountAsync(x => x.Action == "ai.run.cancel_requested", Ct));
    }

    // The request asks the running instance's holder to stop: its hold's token cancels the model call within a renewal, and the run ends as
    // cancelled with the instance's lease ended. Split, the request reaches AI API over gRPC and the executor in another process learns of it
    // from the database alone.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_running_executor_observes_cancellation_and_ends_the_run(bool split)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var model = new ScriptedModel().Hold();
        await using var hosts = await RunHosts.StartAsync(fixture, split, model);
        var run = (await hosts.StartRunAsync(seeded.Profile)).RunId!.Value;
        await model.HeldCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        var requested = await hosts.Invoke(new CancelAgentRunRequest { RunId = run });
        Assert.Equal(CancelAgentRunOutcome.Requested, requested.Outcome);
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using var db = fixture.TenantDb();
        var ended = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((AgentRunOutcome.Cancelled, 0, 1), (ended.Outcome, ended.FinalCallsReserved, ended.ModelCallsAdmitted));
        Assert.Equal(AgentInstanceState.Cancelled, (await db.AgentInstances.SingleAsync(Ct)).State);
        Assert.Equal(ModelCallState.Interrupted, (await db.ModelCalls.SingleAsync(Ct)).State);
        Assert.Equal(AgentAttemptOutcome.Cancelled, (await db.AgentInstanceAttempts.SingleAsync(Ct)).Outcome);
        var payloads = (await db.AgentStreamEvents.OrderBy(x => x.Sequence).Select(x => x.Payload).ToListAsync(Ct));
        Assert.Contains(new RunStateChangedEvent { Status = AgentRunStatus.CancelRequested }, payloads);
        Assert.Equivalent(new RunCompletedEvent { Outcome = AgentRunOutcome.Cancelled }, payloads[^1], strict: true);
        Assert.Equal((0, 0), (await ExecutionTestHost.LeasedAsync(hosts.Executor, db), await ExecutionTestHost.DueAsync(hosts.Executor, db)));
    }

    // A cancellation request outlives the holder it was meant for: the executor that takes the instance over starts with its token cancelled,
    // and its first transaction still ends the instance and the run as cancelled.
    [Fact]
    public async Task A_takeover_of_an_instance_asked_to_stop_cancels_the_run()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var api = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var run = (await ExecutionTestHost.StartRunAsync(api, fixture, seeded.Profile)).RunId!.Value;
        var instance = await ExecutionTestHost.RootAsync(fixture);
        Assert.NotNull(await ExecutionTestHost.ClaimAsync(api, fixture, instance));
        Assert.Equal(CancelAgentRunOutcome.Requested, (await ExecutionTestHost.Invoke(api, new CancelAgentRunRequest { RunId = run }, fixture.Authority)).Outcome);
        // The holder is gone before it observed the request.
        await ExecutionTestHost.ExpireLeaseAsync(api, instance);

        var model = new ScriptedModel();
        using var executor = await ExecutionTestHost.StartAsync(fixture, model, executorOnly: true);
        await ExecutionTestHost.UntilEndedAsync(fixture, run, TimeSpan.FromSeconds(20));
        await using var db = fixture.TenantDb();
        Assert.Equal(AgentRunOutcome.Cancelled, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
        Assert.Equal(AgentInstanceState.Cancelled, (await db.AgentInstances.SingleAsync(Ct)).State);
        Assert.Equal((0, 0), (await ExecutionTestHost.LeasedAsync(executor, db), await ExecutionTestHost.DueAsync(executor, db)));
        Assert.Empty(model.Requests);
    }

    // Only the run's actor cancels it here: AI management does not reach another actor's run, which cannot be told from a missing one.
    [Fact]
    public async Task Another_actor_s_run_is_not_disclosed_even_to_administrators()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        var member = fixture.Authority with { ActorId = fixture.OtherActor, ContinuityId = Guid.NewGuid() };
        var members = (await ExecutionTestHost.Invoke(host, new StartAgentRunRequest
        {
            ClientMessageId = Guid.NewGuid(), Text = "A member's question", ProfileId = seeded.Profile
        }, member)).RunId!.Value;
        foreach (var (target, caller) in new[] { (run, member), (Guid.NewGuid(), member), (members, fixture.Authority) })
        {
            var failure = await Assert.ThrowsAsync<Corfedo.Contracts.Execution.OperationFailure>(() =>
                ExecutionTestHost.Invoke(host, new CancelAgentRunRequest { RunId = target }, caller));
            Assert.Equal((Corfedo.Contracts.Execution.FailureCode.NotFound, "The run does not exist."), (failure.Code, failure.Message));
        }
        await using var db = fixture.TenantDb();
        Assert.Equal(0, await db.AgentRuns.CountAsync(x => x.CancellationRequestedAt != null, Ct));
    }
}
