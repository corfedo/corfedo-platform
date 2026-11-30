using System.Text.Json;
using Corfedo.Ai.Files.Tools;
using Corfedo.Ai.Prompts;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Contracts.Ai;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace Corfedo.Ai.Tests.Execution.Writing;

/// <summary>Delegate and client tool calls of a step: subagents started fresh or forked, their admission bounds, and client argument checks.</summary>
[Trait("Category", "Integration")]
public sealed class StepWaitsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Both children finish at once; the parent is dispatched once and continues with both answers in call order. A fresh child sees only
    // its task; a forked one sees the parent's transcript before the delegating step.
    [Fact]
    public async Task Fresh_and_forked_subagents_answer_and_their_parent_continues_once()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        const string freshTask = "Find the index writer.", forkTask = "Check the index reader.";
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (fresh, fork) = (new ScriptedModel().Hold(release.Task), new ScriptedModel().Hold(release.Task));
        var model = new ScriptedModel()
            .Call((CoreTools.SearchCode, new() { ["query"] = "index" }))
            .Call((CoreTools.Delegate, new() { ["task"] = freshTask }), (CoreTools.Delegate, new() { ["task"] = forkTask, ["mode"] = "fork" }))
            .Answer("Both answered.")
            .Route(freshTask, fresh).Route(forkTask, fork);
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        await Task.WhenAll(fresh.HeldCallStarted.Task, fork.HeldCallStarted.Task).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        release.SetResult();
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using var db = fixture.TenantDb();
        var ended = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((AgentRunOutcome.Completed, 0, 5), (ended.Outcome, ended.FinalCallsReserved, ended.ModelCallsAdmitted));
        var root = await ExecutionTestHost.RootAsync(fixture);
        var delegates = await db.ToolInvocations.Where(x => x.Name == CoreTools.Delegate).OrderBy(x => x.Ordinal).ToListAsync(Ct);
        Assert.All(delegates, x => Assert.Equal((ToolInvocationKind.Delegate, ToolInvocationState.Completed, 2), (x.Kind, x.State, x.StepNumber)));
        var children = await db.AgentInstances.Where(x => x.ParentInvocationId != null).ToDictionaryAsync(x => x.ParentInvocationId!.Value, Ct);
        Assert.Equal((AgentInstanceMode.Fresh, 1, root), (children[delegates[0].ToolInvocationId].Mode, children[delegates[0].ToolInvocationId].Depth,
            children[delegates[0].ToolInvocationId].ParentInstanceId!.Value));
        Assert.Equal(AgentInstanceMode.Fork, children[delegates[1].ToolInvocationId].Mode);
        Assert.All(children.Values, x => Assert.Equal((AgentInstanceState.Completed, false), (x.State, x.FinalCallReserved)));
        Assert.All(await db.AgentWaits.ToListAsync(Ct), x => Assert.Equal((AgentWaitState.Resolved, AgentWaitOutcome.Result), (x.State, x.Outcome)));

        // One attempt awaited the children and one completed: the last resolution dispatched the parent once.
        Assert.Equal([AgentAttemptOutcome.Awaiting, AgentAttemptOutcome.Completed],
            await db.AgentInstanceAttempts.Where(x => x.AgentInstanceId == root).OrderBy(x => x.AttemptNumber).Select(x => x.Outcome!.Value).ToListAsync(Ct));
        Assert.Equal(0, await ExecutionTestHost.DueAsync(host, db));
        var results = model.Requests[^1].Messages[^1];
        Assert.Equal(ChatRole.Tool, results.Role);
        Assert.Equal(delegates.Select(x => AgentRequests.CallId(x.ToolInvocationId)), results.Contents.OfType<FunctionResultContent>().Select(x => x.CallId));
        foreach (var result in results.Contents.OfType<FunctionResultContent>())
        {
            using var answer = JsonDocument.Parse((string)result.Result!);
            Assert.Equal(("Partial answer.", "completed"), (answer.RootElement.GetProperty("answer").GetString(), answer.RootElement.GetProperty("outcome").GetString()));
        }

        Assert.Equal([ChatRole.System, ChatRole.User], fresh.Requests[0].Messages.Select(x => x.Role));
        // The fresh child runs with the subagent composition: its own system prompt and the run's tools without return_artifact; its depth
        // of 1 is below the maximum of 2, so it keeps delegate.
        Assert.Equal($"<delegated_task>{freshTask}</delegated_task>", fresh.Requests[0].Messages[1].Text);
        Assert.Equal(CoreTools.Names.Where(x => x != FileTools.ReturnArtifact), fresh.Requests[0].Options.Tools!.Select(x => x.Name));
        Assert.Contains("your answer goes to that agent, not to the user", fresh.Requests[0].Messages[0].Text);
        Assert.DoesNotContain("delegated_task", model.Requests[0].Messages[0].Text);
        Assert.Equal(AgentComposition.Subagent, children[delegates[0].ToolInvocationId].Composition);
        // The fork holds the run context with the message and the first tool round, then the task; not the delegating step.
        var forked = fork.Requests[0].Messages;
        Assert.Equal([ChatRole.System, ChatRole.User, ChatRole.Assistant, ChatRole.Tool, ChatRole.User], forked.Select(x => x.Role));
        Assert.Equal(CoreTools.SearchCode, Assert.Single(forked[2].Contents.OfType<FunctionCallContent>()).Name);
        // The fork keeps the root's main composition, so the rule a subagent composition carries precedes its task.
        Assert.Equal(AgentRequests.DelegatedTask(forkTask, [AgentRequests.ReturnArtifactRule]), forked[^1].Text);
        Assert.Equal(model.Requests[0].Messages[0].Text, forked[0].Text);
        Assert.Equal(AgentComposition.Main, children[delegates[1].ToolInvocationId].Composition);
        Assert.Equal(CoreTools.Names, fork.Requests[0].Options.Tools!.Select(x => x.Name));

        var events = await db.AgentStreamEvents.OrderBy(x => x.Sequence).Select(x => x.Payload).ToListAsync(Ct);
        Assert.Equal(children.Values.Select(x => x.AgentInstanceId).Order(),
            events.OfType<WaitStartedEvent>().Select(x => Assert.IsType<Guid>(x.ChildInstanceId)).Order());
        Assert.Equal(2, events.OfType<ToolCompletedEvent>().Count(x => delegates.Any(d => d.ToolInvocationId == x.ToolInvocationId)));
    }

    // Delegate calls beyond the per-response limit, with invalid arguments or beyond the fan-out are answered at once, and a subagent at the
    // maximum depth cannot delegate further: a fork keeps the root's tools, so its delegate call is refused.
    [Fact]
    public async Task Delegation_beyond_the_call_limit_fan_out_and_depth_is_answered_with_typed_failures()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        const string task = "Find the index writer.";
        var child = new ScriptedModel().Call((CoreTools.Delegate, new() { ["task"] = "Deeper." })).Answer("Done myself.");
        var model = new ScriptedModel()
            .Call((CoreTools.Delegate, new() { ["task"] = task, ["mode"] = "fork" }), (CoreTools.Delegate, new() { ["task"] = "Second." }),
                (CoreTools.Delegate, new() { ["mode"] = "fork" }), (CoreTools.Delegate, new() { ["task"] = "Over the limit." }))
            .Answer("Done.")
            .Route(task, child);
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile,
            new AiRunLimits { MaximumSubagentDepth = 1, MaximumSubagentFanOut = 1, ToolCallsPerResponse = 3 })).RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using var db = fixture.TenantDb();
        var ended = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((AgentRunOutcome.Completed, 0), (ended.Outcome, ended.FinalCallsReserved));
        var root = await ExecutionTestHost.RootAsync(fixture);
        var calls = await db.ToolInvocations.Where(x => x.AgentInstanceId == root).OrderBy(x => x.Ordinal).ToListAsync(Ct);
        Assert.Equal([null, "fan_out_exceeded", "invalid_argument", "invalid_argument"], calls.Select(x => x.ErrorCode));
        var results = await db.AgentTranscript.OfType<TranscriptToolResult>().ToDictionaryAsync(x => x.ToolInvocationId, Ct);
        Assert.Contains("do not match the tool's parameters", results[calls[2].ToolInvocationId].Content);
        Assert.Contains("at most 3 tool calls", results[calls[3].ToolInvocationId].Content);
        Assert.Single(await db.AgentInstances.Where(x => x.ParentInvocationId != null).ToListAsync(Ct));
        var deeper = await db.ToolInvocations.SingleAsync(x => x.AgentInstanceId != root, Ct);
        Assert.Equal(("depth_exceeded", calls[0].ToolInvocationId), (deeper.ErrorCode, deeper.ParentInvocationId!.Value));
        Assert.Equal(1, await db.AgentWaits.CountAsync(Ct));
        Assert.Equal(2, child.Requests.Count);
    }

    // Two delegate calls need two final calls beyond the root's own; with one left, both are answered at once and nothing is reserved.
    [Fact]
    public async Task Delegation_that_the_unreserved_call_budget_cannot_cover_is_budget_insufficient()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var model = new ScriptedModel()
            .Call((CoreTools.Delegate, new() { ["task"] = "One." }), (CoreTools.Delegate, new() { ["task"] = "Two." }))
            .Answer("Done without help.");
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, new AiRunLimits { ModelCallBudget = 3 })).RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using var db = fixture.TenantDb();
        var ended = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((AgentRunOutcome.Completed, 2, 0), (ended.Outcome, ended.ModelCallsAdmitted, ended.FinalCallsReserved));
        Assert.Equal(["budget_insufficient", "budget_insufficient"], await db.ToolInvocations.OrderBy(x => x.Ordinal).Select(x => x.ErrorCode).ToListAsync(Ct));
        Assert.Single(await db.AgentInstances.ToListAsync(Ct));
        Assert.Empty(await db.AgentWaits.ToListAsync(Ct));
        // Every call was answered in the step's commit; the instance was dispatched again without a wait.
        Assert.Equal([AgentAttemptOutcome.Awaiting, AgentAttemptOutcome.Completed],
            await db.AgentInstanceAttempts.OrderBy(x => x.AttemptNumber).Select(x => x.Outcome!.Value).ToListAsync(Ct));
    }

    // Client tool arguments are checked against the declared schema before the call is requested; a conforming call opens its wait and
    // journals the request with the arguments for the caller.
    [Fact]
    public async Task A_client_tool_call_is_requested_only_with_arguments_that_conform_to_its_schema()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var model = new ScriptedModel()
            .Call((ExecutionTestHost.OpenEditor.Name, new() { ["path"] = 5 }), (ExecutionTestHost.OpenEditor.Name, new() { ["path"] = "src/a.cs" }));
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, clientTools: [ExecutionTestHost.OpenEditor])).RunId!.Value;
        await ExecutionTestHost.UntilAsync(fixture, async db => await db.AgentInstances.AnyAsync(x => x.State == AgentInstanceState.Awaiting, Ct), "awaiting");

        await using var db = fixture.TenantDb();
        var calls = await db.ToolInvocations.OrderBy(x => x.Ordinal).ToListAsync(Ct);
        Assert.All(calls, x => Assert.Equal(ToolInvocationKind.Client, x.Kind));
        Assert.Equal([ToolInvocationState.Failed, ToolInvocationState.Started], calls.Select(x => x.State));
        var invalid = await db.AgentTranscript.OfType<TranscriptToolResult>().SingleAsync(Ct);
        Assert.Equal(calls[0].ToolInvocationId, invalid.ToolInvocationId);
        Assert.Contains("/path", invalid.Content);
        var wait = Assert.IsType<ClientToolWait>(await db.AgentWaits.SingleAsync(Ct));
        Assert.Equal((calls[1].ToolInvocationId, AgentWaitState.Open), (wait.ToolInvocationId, wait.State));
        Assert.InRange(wait.Deadline - wait.CreatedAt, TimeSpan.FromSeconds(299), TimeSpan.FromSeconds(301));

        var events = await db.AgentStreamEvents.OrderBy(x => x.Sequence).Select(x => x.Payload).ToListAsync(Ct);
        var requested = Assert.Single(events.OfType<WaitStartedEvent>());
        Assert.Equal((AgentWaitKind.ClientTool, calls[1].ToolInvocationId, "open_editor", wait.Deadline),
            (requested.WaitKind, requested.ToolInvocationId, requested.Name, requested.Deadline));
        using var arguments = JsonDocument.Parse(requested.Arguments!);
        Assert.Equal("src/a.cs", arguments.RootElement.GetProperty("path").GetString());
        Assert.Equal(AgentRunStatus.WaitingForClient, events.OfType<RunStateChangedEvent>().Last().Status);
        Assert.Null(await db.AgentRuns.Select(x => x.Outcome).SingleAsync(Ct));
        // Both calls journal as client calls, including the one answered at once.
        Assert.Equal([true, true], events.OfType<ToolStartedEvent>().Select(x => x.Client));
        Assert.True(Assert.Single(events.OfType<ToolCompletedEvent>()).Client);
    }
}
