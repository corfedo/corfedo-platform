using Corfedo.Ai.Prompts;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Contracts.Ai;
using Corfedo.Data.Entities.Ai;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace Corfedo.Ai.Tests.Execution.Waits;

/// <summary>An instance awaiting its turn's subagent and client tool waits without a lease, its dispatch, recovery and cancellation.</summary>
[Trait("Category", "Integration")]
public sealed class AwaitAgentInstanceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Task = "Find where the index is uploaded.";

    // A turn with a delegate and a client tool call continues once both waits resolved, whichever resolves first, with both results in call
    // order. Split, the executor hosts AI Executor alone and the client reaches AI API over gRPC.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task A_turn_with_delegate_and_client_waits_continues_after_both_in_either_order(bool subagentFirst, bool split)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ScriptedModel()
            .Call((CoreTools.Delegate, new() { ["task"] = Task }), (ExecutionTestHost.OpenEditor.Name, new() { ["path"] = "src/a.cs" }))
            .Answer("Uploaded by the worker.")
            .Route(Task, new ScriptedModel().Hold(release.Task));
        await using var hosts = await RunHosts.StartAsync(fixture, split, model);
        var run = (await hosts.StartRunAsync(seeded.Profile, [ExecutionTestHost.OpenEditor])).RunId!.Value;
        var client = await OpenClientCallAsync(fixture);
        var root = await ExecutionTestHost.RootAsync(fixture);

        if (subagentFirst)
        {
            release.SetResult();
            await ExecutionTestHost.UntilAsync(fixture, db => db.AgentWaits.OfType<SubagentWait>().AnyAsync(x => x.State == AgentWaitState.Resolved, Ct), "child answer");
            await AssertAwaitingAsync(fixture, root);
            Assert.Equal(SubmitClientToolResultOutcome.Accepted, await SubmitAsync(hosts, run, client));
        }
        else
        {
            Assert.Equal(SubmitClientToolResultOutcome.Accepted, await SubmitAsync(hosts, run, client));
            await AssertAwaitingAsync(fixture, root);
            release.SetResult();
        }
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using var db = fixture.TenantDb();
        Assert.Equal(AgentRunOutcome.Completed, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
        Assert.Equal([AgentAttemptOutcome.Awaiting, AgentAttemptOutcome.Completed],
            await db.AgentInstanceAttempts.Where(x => x.AgentInstanceId == root).OrderBy(x => x.AttemptNumber).Select(x => x.Outcome!.Value).ToListAsync(Ct));
        var calls = await db.ToolInvocations.Where(x => x.AgentInstanceId == root).OrderBy(x => x.Ordinal).ToListAsync(Ct);
        Assert.All(calls, x => Assert.Equal(ToolInvocationState.Completed, x.State));
        var results = Assert.IsType<ChatMessage>(model.Requests[^1].Messages[^1]);
        Assert.Equal(calls.Select(x => AgentRequests.CallId(x.ToolInvocationId)), results.Contents.OfType<FunctionResultContent>().Select(x => x.CallId));
        Assert.Equal("""{"opened":true}""", results.Contents.OfType<FunctionResultContent>().Last().Result);
        var states = (await db.AgentStreamEvents.OrderBy(x => x.Sequence).Select(x => x.Payload).ToListAsync(Ct)).OfType<RunStateChangedEvent>()
            .Select(x => x.Status).ToArray();
        Assert.Equal([AgentRunStatus.Queued, AgentRunStatus.Running, AgentRunStatus.WaitingForClient, AgentRunStatus.Running], states);
    }

    // The executor process exits while the root agent awaits a subagent and a client tool call and the subagent's model call streams. The
    // sweep of another executor reclaims the subagent; the awaiting root holds no lease and continues once both waits resolve. The client
    // call is requested once. Split, the executors host AI Executor alone and the client reaches AI API over gRPC.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_killed_executor_s_waiting_run_resumes_elsewhere_from_committed_state(bool split)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var connection = await fixture.Database.CreateRuntimeConnectionAsync();
        await using var hosts = await RunHosts.StartAsync(fixture, split, split ? null : new ScriptedModel(), consume: false);
        var run = (await hosts.StartRunAsync(seeded.Profile, [ExecutionTestHost.OpenEditor])).RunId!.Value;
        if (!split) await hosts.StopAsync(hosts.Executor);

        var crashed = await TestProcess.RunAsync("dotnet", [typeof(AwaitAgentInstanceTests).Assembly.Location, "kill-agent-executor-waiting", .. split ? ["split"] : Array.Empty<string>()],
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
            Assert.Equal(AgentInstanceState.Running, (await db.AgentInstances.SingleAsync(x => x.AgentInstanceId != root, Ct)).State);
        }

        var model = new ScriptedModel().Answer("Uploaded by the worker.").Route(Faults.Program.WaitingTask, new ScriptedModel().Answer("The worker uploads it."));
        var executor = await hosts.StartExecutorAsync(model);
        // The open client call keeps the parent awaiting whatever the reclaimed subagent does.
        var parent = await ExecutionTestHost.LeaseAsync(executor, root);
        Assert.Equal(((DateTimeOffset?)null, (DateTimeOffset?)null), (parent.ExpiresAt, parent.DueAt));
        Assert.Equal(SubmitClientToolResultOutcome.Accepted, await SubmitAsync(hosts, run, await OpenClientCallAsync(fixture)));
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using (var db = fixture.TenantDb())
        {
            Assert.Equal(AgentRunOutcome.Completed, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
            var child = await db.AgentInstances.SingleAsync(x => x.AgentInstanceId != root, Ct);
            Assert.Equal([AgentAttemptOutcome.Interrupted, AgentAttemptOutcome.Completed],
                await db.AgentInstanceAttempts.Where(x => x.AgentInstanceId == child.AgentInstanceId).OrderBy(x => x.AttemptNumber).Select(x => x.Outcome!.Value).ToListAsync(Ct));
            Assert.Equal([AgentAttemptOutcome.Awaiting, AgentAttemptOutcome.Completed],
                await db.AgentInstanceAttempts.Where(x => x.AgentInstanceId == root).OrderBy(x => x.AttemptNumber).Select(x => x.Outcome!.Value).ToListAsync(Ct));
            Assert.Single(await db.AgentWaits.OfType<ClientToolWait>().ToListAsync(Ct));
            Assert.Single((await db.AgentStreamEvents.Select(x => x.Payload).ToListAsync(Ct)).OfType<WaitStartedEvent>(), x => x.WaitKind == AgentWaitKind.ClientTool);
        }
        Assert.Single(model.Requests);
    }

    // Cancellation ends the awaiting parent and resolves its waits at once; the running subagent observes it and the run ends cancelled.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelling_the_run_cancels_its_subagents_and_waits(bool split)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var child = new ScriptedModel().Hold();
        var model = new ScriptedModel().Call((CoreTools.Delegate, new() { ["task"] = Task })).Route(Task, child);
        await using var hosts = await RunHosts.StartAsync(fixture, split, model);
        var run = (await hosts.StartRunAsync(seeded.Profile)).RunId!.Value;
        await child.HeldCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await AssertAwaitingAsync(fixture, await ExecutionTestHost.RootAsync(fixture));

        var cancelled = await hosts.Invoke(new CancelAgentRunRequest { RunId = run });
        Assert.Equal(CancelAgentRunOutcome.Requested, cancelled.Outcome);
        await using (var db = fixture.TenantDb())
        {
            var wait = await db.AgentWaits.SingleAsync(Ct);
            Assert.Equal((AgentWaitState.Resolved, AgentWaitOutcome.Cancelled), (wait.State, wait.Outcome));
        }
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using var ended = fixture.TenantDb();
        Assert.Equal(AgentRunOutcome.Cancelled, (await ended.AgentRuns.SingleAsync(Ct)).Outcome);
        Assert.All(await ended.AgentInstances.ToListAsync(Ct), x => Assert.Equal(AgentInstanceState.Cancelled, x.State));
        // The subagent's streaming call never completed its step.
        var root = await ExecutionTestHost.RootAsync(fixture);
        Assert.Equal(ModelCallState.Interrupted, (await ended.ModelCalls.SingleAsync(x => x.AgentInstanceId != root, Ct)).State);
    }

    private static async Task<Guid> OpenClientCallAsync(IdentityFixture fixture)
    {
        await ExecutionTestHost.UntilAsync(fixture, db => db.AgentWaits.OfType<ClientToolWait>().AnyAsync(Ct), "client tool wait");
        await using var db = fixture.TenantDb();
        return await db.AgentWaits.OfType<ClientToolWait>().Select(x => x.ToolInvocationId).SingleAsync(Ct);
    }

    private static async Task AssertAwaitingAsync(IdentityFixture fixture, Guid instance) =>
        await ExecutionTestHost.UntilAsync(fixture, db => db.AgentInstances.AnyAsync(x => x.AgentInstanceId == instance && x.State == AgentInstanceState.Awaiting, Ct),
            "awaiting parent");

    private static async Task<SubmitClientToolResultOutcome> SubmitAsync(RunHosts hosts, Guid run, Guid invocation) =>
        (await hosts.Invoke(new SubmitClientToolResultsRequest { RunId = run, Results = [new() { ToolInvocationId = invocation, Result = """{"opened":true}""" }] })).Outcomes.Single().Outcome;
}
