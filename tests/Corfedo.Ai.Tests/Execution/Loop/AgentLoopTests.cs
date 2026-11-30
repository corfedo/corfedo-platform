using Corfedo.Ai.Prompts;
using Corfedo.Ai.Execution.Admission;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Ai.Execution.Writing;
using Corfedo.Contracts.Ai;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace Corfedo.Ai.Tests.Execution.Loop;

[Trait("Category", "Integration")]
public sealed class AgentLoopTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_run_answers_after_a_tool_round_and_commits_its_transcript_journal_and_calls()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var model = new ScriptedModel()
            .Call(("not_offered", new() { ["q"] = "x" }), (CoreTools.SearchCode, new() { ["query"] = "index build" }), (CoreTools.ListTree, new() { ["repository"] = "x" }))
            .Answer("The index is built by the engine worker.");
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var started = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, new AiRunLimits { ToolCallsPerResponse = 2 });
        await ExecutionTestHost.UntilEndedAsync(fixture, started.RunId!.Value);

        await using var db = fixture.TenantDb();
        var run = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((AgentRunOutcome.Completed, 2, 0), (run.Outcome, run.ModelCallsAdmitted, run.FinalCallsReserved));
        var instance = await db.AgentInstances.SingleAsync(Ct);
        Assert.Equal((AgentInstanceState.Completed, 1L, false), (instance.State, await ExecutionTestHost.EpochAsync(host, instance.AgentInstanceId), instance.FinalCallReserved));
        Assert.Equal(AgentAttemptOutcome.Completed, (await db.AgentInstanceAttempts.SingleAsync(Ct)).Outcome);
        var calls = await db.ModelCalls.OrderBy(x => x.AdmittedAt).ToListAsync(Ct);
        Assert.All(calls, call => Assert.Equal((ModelCallState.Settled, ModelCallKind.Normal, (long?)100), (call.State, call.Kind, call.InputTokens)));

        // Transcript: run context, user input, the step's text and calls, their results, then the answer.
        var transcript = await db.AgentTranscript.OrderBy(x => x.Ordinal).ToListAsync(Ct);
        Assert.Equal([typeof(TranscriptRuntimeNote), typeof(TranscriptUserInput), typeof(TranscriptAssistantText), typeof(TranscriptToolCall),
            typeof(TranscriptToolCall), typeof(TranscriptToolCall), typeof(TranscriptToolResult), typeof(TranscriptToolResult), typeof(TranscriptToolResult),
            typeof(TranscriptAssistantText)], transcript.Select(x => x.GetType()));
        var results = transcript.OfType<TranscriptToolResult>().ToDictionary(x => x.ToolInvocationId);
        var invocations = await db.ToolInvocations.OrderBy(x => x.Ordinal).ToListAsync(Ct);
        Assert.Equal(["invalid_argument", null, "invalid_argument"], invocations.Select(x => x.ErrorCode));
        Assert.Contains("not available in this run", results[invocations[0].ToolInvocationId].Content);
        Assert.Contains("at most 2 tool calls", results[invocations[2].ToolInvocationId].Content);
        Assert.Equal([true, false, true], invocations.Select(x => results[x.ToolInvocationId].IsError));
        Assert.Equal("The index is built by the engine worker.", ((TranscriptAssistantText)transcript[^1]).Text);

        // The second request replays the first step with every call paired with its result, under the invocation IDs.
        var second = model.Requests[1].Messages;
        var assistant = second.Single(x => x.Role == ChatRole.Assistant);
        Assert.Equal(invocations.Select(x => AgentRequests.CallId(x.ToolInvocationId)), assistant.Contents.OfType<FunctionCallContent>().Select(x => x.CallId));
        Assert.Equal(invocations.Select(x => AgentRequests.CallId(x.ToolInvocationId)),
            second.Single(x => x.Role == ChatRole.Tool).Contents.OfType<FunctionResultContent>().Select(x => x.CallId));
        Assert.Equal(ChatToolMode.Auto, model.Requests[1].Options.ToolMode);
        Assert.Equal(CoreTools.Names, model.Requests[0].Options.Tools!.Select(x => x.Name));

        // The journal is contiguous and ends with exactly one terminal event.
        var events = await db.AgentStreamEvents.OrderBy(x => x.Sequence).ToListAsync(Ct);
        Assert.Equal(Enumerable.Range(1, events.Count).Select(x => (long)x), events.Select(x => x.Sequence));
        Assert.Equal(run.LastEventSequence, events[^1].Sequence);
        var kinds = events.Select(x => x.Kind).ToArray();
        Assert.Equal([AgentEventKind.StateChanged, AgentEventKind.StateChanged, AgentEventKind.AttemptStarted], kinds[..3]);
        Assert.Equal(AgentEventKind.RunCompleted, kinds[^1]);
        Assert.Single(kinds, AgentEventKind.RunCompleted);
        Assert.Equal(2, kinds.Count(x => x == AgentEventKind.StepCompleted));
        Assert.Equal(3, kinds.Count(x => x == AgentEventKind.ToolStarted));
        Assert.Equal(3, kinds.Count(x => x == AgentEventKind.ToolCompleted));
        var streamed = string.Concat(events.Select(x => x.Payload).OfType<TextDeltaEvent>().Select(x => x.Text));
        Assert.Equal("Looking.The index is built by the engine worker.", streamed);
    }

    // Split, an executor's tool call reaches the Gateway of the AI API process over its internal listener through the executor's composed
    // Gateway client, as the AI Executor workload asserting the run.
    [Fact]
    public async Task A_split_executors_tool_call_reaches_the_gateway_over_its_internal_listener()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var model = new ScriptedModel().Call((CoreTools.SearchCode, new() { ["query"] = "index build" })).Answer("Searched.");
        var operations = new System.Collections.Concurrent.ConcurrentQueue<System.Diagnostics.Activity>();
        using var listener = new System.Diagnostics.ActivityListener
        {
            ShouldListenTo = source => source.Name == "Corfedo.Operations",
            Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) => System.Diagnostics.ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = operations.Enqueue
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);
        await using var hosts = await RunHosts.StartAsync(fixture, split: true, model);
        var run = (await hosts.StartRunAsync(seeded.Profile)).RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using var db = fixture.TenantDb();
        Assert.Equal(AgentRunOutcome.Completed, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
        Assert.Null((await db.ToolInvocations.SingleAsync(Ct)).ErrorCode);
        Assert.Contains(operations, operation => operation.OperationName == "search.code" && (string?)operation.GetTagItem("transport") == "remote"
            && (string?)operation.GetTagItem("channel") == "ai");
    }

    [Fact]
    public async Task The_final_call_keeps_the_tools_allows_none_and_completes_budget_limited()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var model = new ScriptedModel().Call((CoreTools.SearchCode, new() { ["query"] = "x" })).Answer("From what I found: nothing yet.");
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var started = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, new AiRunLimits { ModelCallBudget = 2 });
        await ExecutionTestHost.UntilEndedAsync(fixture, started.RunId!.Value);

        await using var db = fixture.TenantDb();
        var run = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((AgentRunOutcome.CompletedBudgetLimited, 2, 0), (run.Outcome, run.ModelCallsAdmitted, run.FinalCallsReserved));
        Assert.Equal([ModelCallKind.Normal, ModelCallKind.Final], await db.ModelCalls.OrderBy(x => x.AdmittedAt).Select(x => x.Kind).ToListAsync(Ct));
        var final = model.Requests[1];
        Assert.Equal((ChatToolMode.None, CoreTools.Names.Count), (final.Options.ToolMode, final.Options.Tools!.Count));
        Assert.Equal(AgentRequests.FinalCallNote, final.Messages[^1].Text);
    }

    [Fact]
    public async Task A_max_tokens_stop_completes_truncated()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var model = new ScriptedModel().Answer("A long answer that was cut", ChatFinishReason.Length);
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var started = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile);
        await ExecutionTestHost.UntilEndedAsync(fixture, started.RunId!.Value);

        await using var db = fixture.TenantDb();
        Assert.Equal(AgentRunOutcome.CompletedTruncated, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
        Assert.Equal(AgentStepFinish.Length, (await db.AgentStreamEvents.Select(x => x.Payload).ToListAsync(Ct)).OfType<StepCompletedEvent>().Single().Finish);
    }

    [Fact]
    public async Task A_deterministic_provider_failure_fails_the_run_with_its_category()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var model = new ScriptedModel().Fail(new AgentModelException("provider_authentication", transient: false, "The key was rejected."));
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var started = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile);
        await ExecutionTestHost.UntilEndedAsync(fixture, started.RunId!.Value);

        await using var db = fixture.TenantDb();
        var run = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((AgentRunOutcome.Failed, "provider_authentication", 0), (run.Outcome, run.FailureCategory, run.FinalCallsReserved));
        var instance = await db.AgentInstances.SingleAsync(Ct);
        Assert.Equal((AgentInstanceState.Failed, "provider_authentication"), (instance.State, instance.FailureCategory));
        // The admitted call was never settled by a step, so it ends interrupted with unknown usage.
        var call = await db.ModelCalls.SingleAsync(Ct);
        Assert.Equal((ModelCallState.Interrupted, (long?)null), (call.State, call.InputTokens));
        var terminal = (await db.AgentStreamEvents.OrderBy(x => x.Sequence).ToListAsync(Ct))[^1].Payload;
        Assert.Equivalent(new RunCompletedEvent { Outcome = AgentRunOutcome.Failed, FailureCategory = "provider_authentication" }, terminal, strict: true);
    }

    // A resumed instance reuses committed results and repeats only the unanswered read-only call under its invocation ID; the request
    // holds the results in call order, as the original attempt would have sent them.
    [Fact]
    public async Task Resume_repeats_unanswered_calls_and_reuses_committed_results()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var (search, read) = (Guid.NewGuid(), Guid.NewGuid());
        Guid run;
        using (var api = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false))
        {
            run = (await ExecutionTestHost.StartRunAsync(api, fixture, seeded.Profile)).RunId!.Value;
            var claim = (await ExecutionTestHost.ClaimAsync(api, fixture, await ExecutionTestHost.RootAsync(fixture)))!;
            var admitted = await ExecutionTestHost.System(api, new AdmitModelCall { Fence = claim.Fence, StepNumber = 1, Model = claim.Model, ProviderConnectionId = seeded.Connection, EstimatedInputTokens = 1000, MaximumOutputTokens = 1000 });
            Assert.Equal(AgentWriteResult.Committed, await ExecutionTestHost.System(api, new CommitAgentWrites
            {
                Fence = claim.Fence,
                Writes =
                [
                    new AgentStepWrite
                    {
                        CallId = admitted.CallId, StepNumber = 1, Finish = AgentStepFinish.ToolCalls,
                        Content =
                        [
                            new AgentToolCallWrite { ToolInvocationId = search, Name = CoreTools.SearchCode, Arguments = "{}", Kind = ToolInvocationKind.Core },
                            new AgentToolCallWrite { ToolInvocationId = read, Name = CoreTools.ReadFile, Arguments = "{}", Kind = ToolInvocationKind.Core }
                        ]
                    },
                    new AgentToolResultWrite { ToolInvocationId = read, Content = "committed", DurationMilliseconds = 1 }
                ]
            }));
            await ExecutionTestHost.ExpireLeaseAsync(api, claim.Fence.AgentInstanceId);
        }

        var model = new ScriptedModel().Answer("Done.");
        using var executor = await ExecutionTestHost.StartAsync(fixture, model);
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using var db = fixture.TenantDb();
        Assert.Equal(AgentRunOutcome.Completed, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
        var results = Assert.Single(model.Requests).Messages.Single(x => x.Role == ChatRole.Tool).Contents.OfType<FunctionResultContent>().ToArray();
        Assert.Equal([AgentRequests.CallId(search), AgentRequests.CallId(read)], results.Select(x => x.CallId));
        Assert.Equal("committed", results[1].Result);
        Assert.Equal([search, read], (await db.AgentTranscript.OrderBy(x => x.Ordinal).ToListAsync(Ct)).OfType<TranscriptToolResult>()
            .Select(x => x.ToolInvocationId).Reverse());
        Assert.Equal(2, await db.ToolInvocations.CountAsync(Ct));
        Assert.Equal(2, (await db.AgentStreamEvents.Select(x => x.Payload).ToListAsync(Ct)).OfType<ToolCompletedEvent>().Count());
    }

    // A write that fails on the database releases the instance: renewal stops, the lease is given up, and the instance is recovered and
    // completes from its committed state.
    [Fact]
    public async Task A_failed_write_releases_the_instance_for_recovery()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = new ScriptedModel().Hold(release.Task).Answer("Recovered answer.");
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        await model.HeldCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        // The run row stays locked past the step commit's lock timeout.
        await using (var blocker = fixture.TenantDb())
        await using (var transaction = await blocker.Database.BeginTransactionAsync(Ct))
        {
            await blocker.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM ai.runs WHERE \"Id\" = {run} FOR UPDATE", Ct);
            release.SetResult();
            await Eventual.UntilAsync(async () => await WaitingAsync(fixture) > 0, "a blocked write", TimeSpan.FromSeconds(30));
            await Eventual.UntilAsync(async () => await WaitingAsync(fixture) == 0, "the lock timeout", TimeSpan.FromSeconds(30));
        }
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using var db = fixture.TenantDb();
        var ended = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((AgentRunOutcome.Completed, (string?)null), (ended.Outcome, ended.FailureCategory));
        Assert.Equal([AgentAttemptOutcome.Interrupted, AgentAttemptOutcome.Completed],
            await db.AgentInstanceAttempts.OrderBy(x => x.AttemptNumber).Select(x => x.Outcome!.Value).ToListAsync(Ct));
        Assert.Equal("Recovered answer.", (await db.AgentTranscript.OfType<TranscriptAssistantText>().SingleAsync(Ct)).Text);
    }

    private static async Task<int> WaitingAsync(Corfedo.Testing.Identity.IdentityFixture fixture)
    {
        await using var db = fixture.SystemDb();
        return await db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM pg_locks WHERE NOT granted").SingleAsync(Ct);
    }
}
