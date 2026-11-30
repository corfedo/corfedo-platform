using Corfedo.Ai.Execution.Admission;
using Corfedo.Ai.Execution.Leases;
using Corfedo.Ai.Execution.Writing;
using Corfedo.Contracts.Ai;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Tests.Execution.Recovery;

[Trait("Category", "Integration")]
public sealed class AgentRecoveryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // An executor process exits during a model call. Its lease expires, another executor takes the still due instance over, and the run
    // completes there from committed state; the interrupted call and attempt stay recorded.
    [Fact]
    public async Task A_killed_executor_s_instance_is_taken_over_and_completed_elsewhere()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var connection = await fixture.Database.CreateRuntimeConnectionAsync();
        // The API process executes nothing on its own; it stays up to read the instance's lease.
        using var api = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var run = (await ExecutionTestHost.StartRunAsync(api, fixture, seeded.Profile)).RunId!.Value;

        var child = await TestProcess.RunAsync("dotnet", [typeof(AgentRecoveryTests).Assembly.Location, "kill-agent-executor"],
            new Dictionary<string, string>
            {
                ["CORFEDO_CRASH_TEST_POSTGRES"] = connection,
                ["CORFEDO_CRASH_TEST_AUTHENTICATION"] = await fixture.Database.CreateAuthenticationConnectionAsync()
            }, "", TimeSpan.FromSeconds(60));
        Assert.True(child.ExitCode == Faults.Program.ExecutorKilled, child.Output);
        await using (var db = fixture.TenantDb())
        {
            var instance = await db.AgentInstances.SingleAsync(Ct);
            Assert.Equal((AgentInstanceState.Running, 1L), (instance.State, await ExecutionTestHost.EpochAsync(api, instance.AgentInstanceId)));
            Assert.Equal(ModelCallState.Admitted, (await db.ModelCalls.SingleAsync(Ct)).State);
        }

        using var survivor = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel().Answer("Recovered answer."));
        await ExecutionTestHost.UntilEndedAsync(fixture, run);
        await using (var db = fixture.TenantDb())
        {
            Assert.Equal(AgentRunOutcome.Completed, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
            var instance = await db.AgentInstances.SingleAsync(Ct);
            // The committed step resets the consecutive recoveries.
            Assert.Equal((AgentInstanceState.Completed, 2L, 0), (instance.State, await ExecutionTestHost.EpochAsync(survivor, instance.AgentInstanceId), instance.ConsecutiveRecoveries));
            Assert.Equal([AgentAttemptOutcome.Interrupted, AgentAttemptOutcome.Completed],
                await db.AgentInstanceAttempts.OrderBy(x => x.AttemptNumber).Select(x => x.Outcome!.Value).ToListAsync(Ct));
            Assert.Equal([ModelCallState.Interrupted, ModelCallState.Settled],
                await db.ModelCalls.OrderBy(x => x.AdmittedAt).Select(x => x.State).ToListAsync(Ct));
            var attempts = (await db.AgentStreamEvents.OrderBy(x => x.Sequence).Select(x => x.Payload).ToListAsync(Ct)).OfType<AttemptStartedEvent>();
            Assert.Equal([1, 2], attempts.Select(x => x.AttemptNumber));
        }
    }

    // A root attempt that starts after text of an uncommitted step was streamed names the first discarded step; one that resumes after a
    // wait, whose step's text was committed, names none.
    [Fact]
    public async Task A_root_attempt_names_the_step_whose_streamed_text_it_discards_and_a_resume_after_a_wait_names_none()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var model = new ScriptedModel().Call((ExecutionTestHost.OpenEditor.Name, new() { ["path"] = "a" })).Hold();
        Guid run;
        using (var first = await ExecutionTestHost.StartAsync(fixture, model, deadlineRecovery: false))
        {
            run = (await ExecutionTestHost.StartRunAsync(first, fixture, seeded.Profile, clientTools: [ExecutionTestHost.OpenEditor])).RunId!.Value;
            await ExecutionTestHost.UntilAsync(fixture, db => db.AgentInstances.AnyAsync(x => x.State == AgentInstanceState.Awaiting, Ct), "awaiting");
            Guid call;
            await using (var db = fixture.TenantDb()) call = await db.ToolInvocations.Select(x => x.ToolInvocationId).SingleAsync(Ct);
            await ExecutionTestHost.Invoke(first, new SubmitClientToolResultsRequest { RunId = run, Results = [new() { ToolInvocationId = call, Result = "{}" }] },
                fixture.Authority);
            await model.HeldCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            await ExecutionTestHost.UntilAsync(fixture, db => db.AgentStreamEvents.AnyAsync(x => x.Kind == AgentEventKind.TextDelta
                && x.Sequence > db.AgentStreamEvents.Where(y => y.Kind == AgentEventKind.StepCompleted).Max(y => y.Sequence), Ct), "uncommitted text");
        }
        using var survivor = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel().Answer("Recovered answer."), options: ExecutionTestHost.Fast);
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using var check = fixture.TenantDb();
        var attempts = (await check.AgentStreamEvents.OrderBy(x => x.Sequence).Select(x => x.Payload).ToListAsync(Ct)).OfType<AttemptStartedEvent>();
        Assert.Equal([(1, (int?)null), (2, null), (3, 2)], attempts.Select(x => (x.AttemptNumber, x.DiscardedStepNumber)));
    }

    // An executor process exits while it runs two subagents of one run and their parent awaits them. Both leases expire, the sweeps of the
    // two surviving executors reclaim the subagents, each completes on whichever survivor claimed it, and the parent continues once: one
    // more attempt and one more model call. Split, every executor hosts AI Executor alone and the run starts through AI API over gRPC.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_killed_executor_s_subagents_are_reclaimed_elsewhere_and_their_parent_continues_once(bool split)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var connection = await fixture.Database.CreateRuntimeConnectionAsync();
        await using var hosts = await RunHosts.StartAsync(fixture, split, split ? null : new ScriptedModel(), consume: false);
        var run = (await hosts.StartRunAsync(seeded.Profile)).RunId!.Value;
        if (!split) await hosts.StopAsync(hosts.Executor);

        var crashed = await TestProcess.RunAsync("dotnet", [typeof(AgentRecoveryTests).Assembly.Location, "kill-agent-executor-fan-out", .. split ? ["split"] : Array.Empty<string>()],
            new Dictionary<string, string>
            {
                ["CORFEDO_CRASH_TEST_POSTGRES"] = connection,
                ["CORFEDO_CRASH_TEST_AUTHENTICATION"] = await fixture.Database.CreateAuthenticationConnectionAsync()
            }, "", TimeSpan.FromSeconds(60));
        Assert.True(crashed.ExitCode == Faults.Program.ExecutorKilled, crashed.Output);
        var root = await ExecutionTestHost.RootAsync(fixture);
        await using (var db = fixture.TenantDb())
        {
            Assert.Equal(AgentInstanceState.Awaiting, (await db.AgentInstances.SingleAsync(x => x.AgentInstanceId == root, Ct)).State);
            Assert.All(await db.AgentInstances.Where(x => x.AgentInstanceId != root).ToListAsync(Ct), x => Assert.Equal(AgentInstanceState.Running, x.State));
            Assert.Equal(2, await db.ModelCalls.CountAsync(x => x.State == ModelCallState.Admitted, Ct));
        }

        ScriptedModel[] survivors = [.. Enumerable.Range(0, 2).Select(_ => Faults.Program.FanOutTasks.Aggregate(new ScriptedModel().Answer("Written and read by the index."),
            (model, task) => model.Route(task, new ScriptedModel().Answer($"Done: {task}"))))];
        foreach (var model in survivors) await hosts.StartExecutorAsync(model);
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using (var db = fixture.TenantDb())
        {
            Assert.Equal(AgentRunOutcome.Completed, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
            var children = await db.AgentInstances.Where(x => x.AgentInstanceId != root).Select(x => x.AgentInstanceId).ToListAsync(Ct);
            Assert.Equal(2, children.Count);
            foreach (var child in children)
                Assert.Equal([AgentAttemptOutcome.Interrupted, AgentAttemptOutcome.Completed],
                    await db.AgentInstanceAttempts.Where(x => x.AgentInstanceId == child).OrderBy(x => x.AttemptNumber).Select(x => x.Outcome!.Value).ToListAsync(Ct));
            Assert.Equal([AgentAttemptOutcome.Awaiting, AgentAttemptOutcome.Completed],
                await db.AgentInstanceAttempts.Where(x => x.AgentInstanceId == root).OrderBy(x => x.AttemptNumber).Select(x => x.Outcome!.Value).ToListAsync(Ct));
            Assert.Equal(2, await db.ModelCalls.CountAsync(x => x.State == ModelCallState.Interrupted, Ct));
            Assert.Equal(0, await ExecutionTestHost.DueAsync(hosts.Executor, db));
            var events = (await db.AgentStreamEvents.OrderBy(x => x.Sequence).Select(x => x.Payload).ToListAsync(Ct)).OfType<AttemptStartedEvent>().ToList();
            Assert.Equal(2, events.Count(x => x.AgentInstanceId == root));
        }
        // The parent's continuation reached one replica once.
        Assert.Equal(1, survivors.Sum(model => model.Requests.Count));
    }

    // A takeover of an instance whose holder was lost settles the interrupted attempt and counts a recovery, keeping the instance due; at most
    // three consecutive recoveries without a committed step, then the next takeover fails the instance and its run.
    [Fact]
    public async Task Takeovers_recover_until_the_consecutive_limit_then_fail_the_run()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        var instance = await ExecutionTestHost.RootAsync(fixture);
        await using (var db = fixture.TenantDb()) Assert.Equal(1, await ExecutionTestHost.DueAsync(host, db));
        Assert.NotNull(await ExecutionTestHost.ClaimAsync(host, fixture, instance));

        for (var recovery = 1; recovery <= 3; recovery++)
        {
            await ExecutionTestHost.ExpireLeaseAsync(host, instance);
            var claim = await ExecutionTestHost.ClaimAsync(host, fixture, instance);
            Assert.Equal(recovery + 1, claim?.Fence.AttemptNumber);
            await using var db = fixture.TenantDb();
            var state = await db.AgentInstances.SingleAsync(Ct);
            Assert.Equal((AgentInstanceState.Running, recovery), (state.State, state.ConsecutiveRecoveries));
            Assert.Equal(1, await ExecutionTestHost.DueAsync(host, db));
            Assert.Equal(AgentAttemptOutcome.Interrupted, (await db.AgentInstanceAttempts.SingleAsync(x => x.AttemptNumber == recovery, Ct)).Outcome);
        }
        await ExecutionTestHost.ExpireLeaseAsync(host, instance);
        Assert.Null(await ExecutionTestHost.ClaimAsync(host, fixture, instance));

        await using (var db = fixture.TenantDb())
        {
            var failed = await db.AgentRuns.SingleAsync(Ct);
            Assert.Equal((AgentRunOutcome.RecoveryExhausted, "recovery_exhausted", 0), (failed.Outcome, failed.FailureCategory, failed.FinalCallsReserved));
            var state = await db.AgentInstances.SingleAsync(Ct);
            Assert.Equal((AgentInstanceState.Failed, 3), (state.State, state.ConsecutiveRecoveries));
            Assert.Equal(0, await ExecutionTestHost.DueAsync(host, db));
            Assert.All(await db.AgentInstanceAttempts.ToListAsync(Ct), x => Assert.NotNull(x.Outcome));
        }
        // The ended lease leaves nothing to claim.
        Assert.Null(await ExecutionTestHost.ClaimAsync(host, fixture, instance));
    }

    // An executor that gives an instance back after a transient failure counts a recovery and makes it due after the recovery backoff; one that
    // stops makes it due at once without counting. Either way the lease ends and the next claim continues as a new attempt.
    [Fact]
    public async Task A_released_instance_is_due_after_the_backoff_or_at_once_on_shutdown()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false,
            options: ExecutionTestHost.Fast with { RecoveryBackoff = TimeSpan.FromSeconds(30) });
        await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile);
        var instance = await ExecutionTestHost.RootAsync(fixture);

        var failed = (await ExecutionTestHost.ClaimAsync(host, fixture, instance))!;
        Assert.True(await ExecutionTestHost.System(host, new ReleaseAgentInstance { Fence = failed.Fence, Shutdown = false }));
        await using (var db = fixture.TenantDb())
        {
            var state = await db.AgentInstances.SingleAsync(Ct);
            Assert.Equal((AgentInstanceState.Runnable, 1, (DateTimeOffset?)null),
                (state.State, state.ConsecutiveRecoveries, (await ExecutionTestHost.LeaseAsync(host, instance)).ExpiresAt));
            Assert.Equal(1, await ExecutionTestHost.DueAsync(host, db));
            Assert.False(await ExecutionTestHost.DueNowAsync(host, instance));
        }
        Assert.Null(await ExecutionTestHost.ClaimAsync(host, fixture, instance));

        // The backoff passes.
        var backoff = await ExecutionTestHost.LeaseAsync(host, instance);
        await ExecutionTestHost.AgeAsync(host, instance, Assert.NotNull(backoff.DueAt) - backoff.ReadAt);
        var stopped = (await ExecutionTestHost.ClaimAsync(host, fixture, instance))!;
        Assert.Equal(2, stopped.Fence.AttemptNumber);
        Assert.True(await ExecutionTestHost.System(host, new ReleaseAgentInstance { Fence = stopped.Fence, Shutdown = true }));
        await using (var db = fixture.TenantDb())
        {
            Assert.Equal(1, (await db.AgentInstances.SingleAsync(Ct)).ConsecutiveRecoveries);
            Assert.True(await ExecutionTestHost.DueNowAsync(host, instance));
        }
        Assert.Equal(3, (await ExecutionTestHost.ClaimAsync(host, fixture, instance))?.Fence.AttemptNumber);
    }

    // The sweep ends an open run at its deadline: its instances time out and the run completes as deadline-limited, once.
    [Fact]
    public async Task The_sweep_ends_a_run_at_its_deadline()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        Assert.NotNull(await ExecutionTestHost.ClaimAsync(host, fixture, await ExecutionTestHost.RootAsync(fixture)));
        await using (var db = fixture.TenantDb())
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE ai.runs SET \"Deadline\" = clock_timestamp() - interval '1 second' WHERE \"Id\" = {run}", Ct);
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using (var db = fixture.TenantDb())
        {
            var ended = await db.AgentRuns.SingleAsync(Ct);
            Assert.Equal((AgentRunOutcome.CompletedDeadlineLimited, 0), (ended.Outcome, ended.FinalCallsReserved));
            Assert.Equal(AgentInstanceState.TimedOut, (await db.AgentInstances.SingleAsync(Ct)).State);
            Assert.Single(await db.AgentStreamEvents.Where(x => x.Kind == AgentEventKind.RunCompleted).ToListAsync(Ct));
        }
    }

    // Cancellation takes precedence over the deadline: a run with both ends as cancelled.
    [Fact]
    public async Task A_cancelled_run_past_its_deadline_ends_as_cancelled()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        Assert.NotNull(await ExecutionTestHost.ClaimAsync(host, fixture, await ExecutionTestHost.RootAsync(fixture)));
        Assert.Equal(CancelAgentRunOutcome.Requested,
            (await ExecutionTestHost.Invoke(host, new CancelAgentRunRequest { RunId = run }, fixture.Authority)).Outcome);
        await using (var db = fixture.TenantDb())
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE ai.runs SET \"Deadline\" = clock_timestamp() - interval '1 second' WHERE \"Id\" = {run}", Ct);
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using (var db = fixture.TenantDb())
        {
            Assert.Equal(AgentRunOutcome.Cancelled, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
            Assert.Equal(AgentInstanceState.Cancelled, (await db.AgentInstances.SingleAsync(Ct)).State);
        }
    }

    // A reservation allows one final-call attempt: when that call is interrupted, the resumed instance cannot call again and fails.
    [Fact]
    public async Task An_interrupted_final_call_fails_the_instance_on_resume()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        Guid run;
        using (var api = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false, deadlineRecovery: false))
        {
            run = (await ExecutionTestHost.StartRunAsync(api, fixture, seeded.Profile, new AiRunLimits { ModelCallBudget = 1 })).RunId!.Value;
            var claim = (await ExecutionTestHost.ClaimAsync(api, fixture, await ExecutionTestHost.RootAsync(fixture)))!;
            Assert.Equal(ModelCallDecision.Final, (await ExecutionTestHost.System(api, new AdmitModelCall
            {
                Fence = claim.Fence, StepNumber = 1, Model = claim.Model, ProviderConnectionId = seeded.Connection, EstimatedInputTokens = 1000, MaximumOutputTokens = 1000
            })).Decision);
            await ExecutionTestHost.ExpireLeaseAsync(api, claim.Fence.AgentInstanceId);
        }

        var model = new ScriptedModel();
        using var executor = await ExecutionTestHost.StartAsync(fixture, model);
        await ExecutionTestHost.UntilEndedAsync(fixture, run);
        await using var db = fixture.TenantDb();
        var ended = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((AgentRunOutcome.Failed, "final_call_interrupted", 1), (ended.Outcome, ended.FailureCategory, ended.ModelCallsAdmitted));
        Assert.Equal(AgentInstanceState.Failed, (await db.AgentInstances.SingleAsync(Ct)).State);
        Assert.Empty(model.Requests);
    }

    // A step interrupted after a committed step is repeated by the next attempt with the same step number; its transcript entries take that
    // number, and every call's attempt is the attempt of its instance with its execution version.
    [Fact]
    public async Task A_step_repeated_after_recovery_keeps_its_step_number()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        Guid run;
        using (var api = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false, deadlineRecovery: false))
        {
            run = (await ExecutionTestHost.StartRunAsync(api, fixture, seeded.Profile)).RunId!.Value;
            var claim = (await ExecutionTestHost.ClaimAsync(api, fixture, await ExecutionTestHost.RootAsync(fixture)))!;
            var first = await ExecutionTestHost.System(api, new AdmitModelCall
            {
                Fence = claim.Fence, StepNumber = 1, Model = claim.Model, ProviderConnectionId = seeded.Connection, EstimatedInputTokens = 1000, MaximumOutputTokens = 1000
            });
            var search = Guid.NewGuid();
            Assert.Equal(AgentWriteResult.Committed, await ExecutionTestHost.System(api, new CommitAgentWrites
            {
                Fence = claim.Fence,
                Writes =
                [
                    new AgentStepWrite
                    {
                        CallId = first.CallId, StepNumber = 1, Finish = AgentStepFinish.ToolCalls,
                        Content = [new AgentToolCallWrite { ToolInvocationId = search, Name = "search_code", Arguments = "{}", Kind = ToolInvocationKind.Core }]
                    },
                    new AgentToolResultWrite { ToolInvocationId = search, Content = "found", DurationMilliseconds = 1 }
                ]
            }));
            Assert.Equal(ModelCallDecision.Normal, (await ExecutionTestHost.System(api, new AdmitModelCall
            {
                Fence = claim.Fence, StepNumber = 2, Model = claim.Model, ProviderConnectionId = seeded.Connection, EstimatedInputTokens = 1000, MaximumOutputTokens = 1000
            })).Decision);
            await ExecutionTestHost.ExpireLeaseAsync(api, claim.Fence.AgentInstanceId);
        }

        using var executor = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel().Answer("Recovered answer."));
        await ExecutionTestHost.UntilEndedAsync(fixture, run);
        await using var db = fixture.TenantDb();
        Assert.Equal(AgentRunOutcome.Completed, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
        var calls = await db.ModelCalls.OrderBy(x => x.AdmittedAt).ToListAsync(Ct);
        Assert.Equal([(1, ModelCallState.Settled, 1), (2, ModelCallState.Interrupted, 1), (2, ModelCallState.Settled, 2)],
            calls.Select(x => (x.StepNumber, x.State, x.AttemptNumber)));
        var attempts = await db.AgentInstanceAttempts.ToListAsync(Ct);
        Assert.All(calls, call => Assert.Equal(call.AttemptNumber,
            attempts.Single(x => x.AgentInstanceId == call.AgentInstanceId && x.ExecutionVersion == call.ExecutionVersion).AttemptNumber));
        var answer = await db.AgentTranscript.OfType<TranscriptAssistantText>().SingleAsync(Ct);
        Assert.Equal((2, "Recovered answer."), (answer.StepNumber, answer.Text));
        Assert.Equal(1, (await db.ToolInvocations.SingleAsync(Ct)).StepNumber);
    }
}
