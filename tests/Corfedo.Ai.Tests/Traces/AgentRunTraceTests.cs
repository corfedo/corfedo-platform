using Corfedo.Ai.Prompts;
using Corfedo.Ai.Execution.Admission;
using Corfedo.Ai.Execution.Writing;
using Corfedo.Contracts.Ai;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Tests.Traces;

/// <summary>The node tree a run's trace builds from its records, and one node's content.</summary>
[Trait("Category", "Integration")]
public sealed class AgentRunTraceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A delegate call expands into its subagent; each call's cost is counted once, in its own node and in the totals of the subtrees above
    // it. The step's node returns its entries and the tool node its call and result. The subagent's node and its delegate call return its
    // composition, and with System prompt the subagent's system prompt, which is not the main agent's.
    [Fact]
    public async Task A_trace_nests_subagents_under_their_delegate_calls_and_counts_each_cost_once()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture, price: 1m);
        const string task = "Find the writer.";
        var model = new ScriptedModel().Call((CoreTools.Delegate, new() { ["task"] = task })).Answer("Done.")
            .Route(task, new ScriptedModel().Answer("In src/writer.cs."));
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        var trace = await ExecutionTestHost.Invoke(host, new GetAgentRunTraceRequest { RunId = run }, fixture.Authority);
        var nodes = trace.Nodes.ToList();
        Assert.Equal([AiTraceNodeKind.Run, AiTraceNodeKind.Agent, AiTraceNodeKind.Attempt, AiTraceNodeKind.ModelCall, AiTraceNodeKind.Tool,
            AiTraceNodeKind.Agent, AiTraceNodeKind.Attempt, AiTraceNodeKind.ModelCall, AiTraceNodeKind.Attempt, AiTraceNodeKind.ModelCall],
            nodes.Select(x => x.Kind));
        Assert.All(nodes.Skip(1), x => Assert.Contains(nodes, y => y.NodeId == x.ParentId && nodes.IndexOf(y) < nodes.IndexOf(x)));
        var rootAttempts = nodes.Where(x => x.Kind == AiTraceNodeKind.Attempt && x.ParentId == nodes[1].NodeId).ToList();
        Assert.Equal([(AiTraceStatus.Completed, (AiAttemptOutcome?)AiAttemptOutcome.Awaiting), (AiTraceStatus.Completed, AiAttemptOutcome.Completed)],
            rootAttempts.Select(x => (x.Status, x.AttemptOutcome)));
        var delegated = nodes.Single(x => x.Kind == AiTraceNodeKind.Tool);
        var child = nodes.Single(x => x.Kind == AiTraceNodeKind.Agent && x.Depth == 1);
        Assert.Equal((delegated.NodeId, CoreTools.Delegate, AiRunToolKind.Delegate), (child.ParentId, delegated.Name, delegated.ToolKind));
        Assert.Contains(task, delegated.Arguments!);
        var calls = nodes.Where(x => x.Kind == AiTraceNodeKind.ModelCall).ToList();
        Assert.Equal([1, 1, 2], calls.Select(x => x.StepNumber));
        Assert.All(calls, x => Assert.Equal((AiTraceStatus.Completed, AiCostSource.Priced), (x.Status, x.CostSource)));
        Assert.Equal(calls[1].Cost, child.TotalCost);
        Assert.Equal(child.TotalCost, delegated.TotalCost);
        Assert.Equal(calls.Sum(x => x.Cost), nodes[0].TotalCost);
        Assert.Equal(trace.Run.CostCommitted, nodes[0].TotalCost);
        Assert.Equal(calls.Sum(x => x.InputTokens), nodes[0].InputTokens);

        var step = await ExecutionTestHost.Invoke(host, new GetAgentTraceNodeRequest { RunId = run, NodeId = calls[0].NodeId }, fixture.Authority);
        Assert.Equal([AiTraceEntryKind.AssistantText, AiTraceEntryKind.ToolCall, AiTraceEntryKind.ToolResult], step.Entries!.Select(x => x.Kind));
        var tool = await ExecutionTestHost.Invoke(host, new GetAgentTraceNodeRequest { RunId = run, NodeId = delegated.NodeId }, fixture.Authority);
        Assert.Equal([AiTraceEntryKind.ToolCall, AiTraceEntryKind.ToolResult], tool.Entries!.Select(x => x.Kind));
        Assert.Contains("In src/writer.cs.", tool.Entries![1].Text!);
        var agent = await ExecutionTestHost.Invoke(host, new GetAgentTraceNodeRequest { RunId = run, NodeId = child.NodeId }, fixture.Authority);
        Assert.Contains(task, Assert.Single(agent.Entries!).Text!);
        Assert.Equal(AiTraceEntryKind.UserInput, agent.Entries![0].Kind);
        Assert.Equal((AiAgentComposition.Subagent, (string?)null), (agent.Agent!.Composition, agent.Agent.SystemPrompt));
        Assert.Contains("delegation", agent.Agent.IncludedSections);
        Assert.Equal(agent.Agent.Composition, tool.Agent!.Composition);
        Assert.Equal(agent.Agent.IncludedSections, tool.Agent.IncludedSections);
        var revision = (await ExecutionTestHost.Invoke(host, new GetAgentTraceLevelsRequest(), fixture.Authority)).Revision;
        await ExecutionTestHost.Invoke(host, new SetAgentTraceLevelsRequest
        {
            OwnRuns = AiTraceLevels.Structure | AiTraceLevels.Content | AiTraceLevels.Costs, EveryRun = AiTraceLevels.Structure, ExpectedRevision = revision
        }, fixture.Authority);
        var prompted = await ExecutionTestHost.Invoke(host, new GetAgentTraceNodeRequest { RunId = run, NodeId = delegated.NodeId, Scope = AiTraceScope.All },
            fixture.Authority);
        var main = await ExecutionTestHost.Invoke(host, new GetAgentTraceNodeRequest { RunId = run, NodeId = "run", Scope = AiTraceScope.All }, fixture.Authority);
        Assert.Equal(AiAgentComposition.Subagent, prompted.Agent!.Composition);
        Assert.Contains("your answer goes to that agent", prompted.Agent.SystemPrompt);
        Assert.DoesNotContain("your answer goes to that agent", main.Inputs!.SystemPrompt);
        Assert.Null(step.Agent);
        var invalid = await Assert.ThrowsAsync<Corfedo.Contracts.Execution.OperationFailure>(() =>
            ExecutionTestHost.Invoke(host, new GetAgentTraceNodeRequest { RunId = run, NodeId = "call:" + Guid.NewGuid().ToString("N") }, fixture.Authority));
        Assert.Equal(Corfedo.Contracts.Execution.FailureCode.NotFound, invalid.Code);
    }

    // A run's turn is its message's position in the conversation; a retry answers the same message and keeps its turn. The list and the
    // trace name the run by its question.
    [Fact]
    public async Task Runs_are_numbered_by_their_message_and_a_retry_keeps_its_turn()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel().Answer("First.").Answer("Second.").Answer("Again."));
        var first = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, text: "Where is the index built?");
        await ExecutionTestHost.UntilEndedAsync(fixture, first.RunId!.Value);
        var second = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, text: "And the reader?", conversation: first.ConversationId)).RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, second);
        var retried = (await ExecutionTestHost.Invoke(host, new RetryAgentRunRequest { RunId = second, ProfileId = seeded.Profile }, fixture.Authority)).RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, retried);

        var listed = (await ExecutionTestHost.Invoke(host, new ListAgentRunsRequest { Scope = AiTraceScope.Own }, fixture.Authority)).Runs;
        Assert.Equal([(retried, 2, "And the reader?"), (second, 2, "And the reader?"), (first.RunId.Value, 1, "Where is the index built?")],
            listed.Select(x => (x.RunId, x.Turn, x.Question)));
        Assert.All(listed, x => Assert.Equal("Where is the index built?", x.ConversationTitle));
        var trace = await ExecutionTestHost.Invoke(host, new GetAgentRunTraceRequest { RunId = retried }, fixture.Authority);
        Assert.Equal((2, "And the reader?"), (trace.Run.Turn, trace.Run.Question));
    }

    // A fork starts with copies of its parent's earlier tool calls; the trace takes each tool call's arguments from the agent that made it, and the
    // fork's node returns that copied context followed by its task.
    [Fact]
    public async Task A_fork_keeps_its_copied_tool_calls_in_its_context_and_out_of_its_steps()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        const string task = "Check the writer.";
        var model = new ScriptedModel().Call((CoreTools.ListTree, new() { ["path"] = "src" }))
            .Call((CoreTools.Delegate, new() { ["task"] = task, ["mode"] = "fork" })).Answer("Done.")
            .Route(task, new ScriptedModel().Answer("Checked."));
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        var nodes = (await ExecutionTestHost.Invoke(host, new GetAgentRunTraceRequest { RunId = run }, fixture.Authority)).Nodes;
        var tools = nodes.Where(x => x.Kind == AiTraceNodeKind.Tool).ToList();
        Assert.Equal([CoreTools.ListTree, CoreTools.Delegate], tools.Select(x => x.Name));
        Assert.Contains("src", tools[0].Arguments!);
        var child = nodes.Single(x => x.Kind == AiTraceNodeKind.Agent && x.Depth == 1);
        var start = await ExecutionTestHost.Invoke(host, new GetAgentTraceNodeRequest { RunId = run, NodeId = child.NodeId }, fixture.Authority);
        Assert.Contains(start.Entries!, x => x.Kind == AiTraceEntryKind.ToolCall && x.ToolName == CoreTools.ListTree);
        Assert.Contains(task, start.Entries![^1].Text!);
        Assert.Equal(AiAgentComposition.Main, start.Agent!.Composition);
        var step = nodes.Single(x => x.Kind == AiTraceNodeKind.ModelCall && x.ParentId!.Contains(child.NodeId["agent:".Length..]));
        var entries = await ExecutionTestHost.Invoke(host, new GetAgentTraceNodeRequest { RunId = run, NodeId = step.NodeId }, fixture.Authority);
        Assert.Equal("Checked.", Assert.Single(entries.Entries!).Text);
    }

    // An interrupted call stays under the attempt it was admitted in, after that attempt's committed step; the next attempt repeats the
    // step with the same number and owns its entries, and an attempt in progress shows its call in progress.
    [Fact]
    public async Task A_recovered_step_appears_as_an_interrupted_call_and_its_repeat_in_the_next_attempt()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture, price: 1m);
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
            await ExecutionTestHost.System(api, new CommitAgentWrites
            {
                Fence = claim.Fence,
                Writes =
                [
                    new AgentStepWrite
                    {
                        CallId = first.CallId, StepNumber = 1, Finish = AgentStepFinish.ToolCalls,
                        Content = [new AgentToolCallWrite { ToolInvocationId = search, Name = CoreTools.SearchCode, Arguments = """{"query":"writer"}""", Kind = ToolInvocationKind.Core }]
                    },
                    new AgentToolResultWrite { ToolInvocationId = search, Content = "found", DurationMilliseconds = 1 }
                ]
            });
            await ExecutionTestHost.System(api, new AdmitModelCall
            {
                Fence = claim.Fence, StepNumber = 2, Model = claim.Model, ProviderConnectionId = seeded.Connection, EstimatedInputTokens = 1000, MaximumOutputTokens = 1000
            });
            var running = await ExecutionTestHost.Invoke(api, new GetAgentRunTraceRequest { RunId = run }, fixture.Authority);
            var progress = running.Nodes[^1];
            Assert.Equal((AiTraceNodeKind.ModelCall, AiTraceStatus.Running, 2, (DateTimeOffset?)null), (progress.Kind, progress.Status, progress.StepNumber, progress.EndedAt));
            Assert.Equal(progress.CostEstimate, progress.Cost);
            Assert.Equal(running.Nodes.Single(x => x.StepNumber == 1 && x.Kind == AiTraceNodeKind.ModelCall).Cost, running.Nodes[0].TotalCost);
            var listed = await ExecutionTestHost.Invoke(api, new ListAgentRunsRequest { Scope = AiTraceScope.Own }, fixture.Authority);
            Assert.Equal((AiTraceStatus.Running, (AiRunOutcome?)null), (listed.Runs.Single().Status, listed.Runs.Single().Outcome));
            await ExecutionTestHost.ExpireLeaseAsync(api, claim.Fence.AgentInstanceId);
        }

        using var executor = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel().Answer("Recovered answer."));
        await ExecutionTestHost.UntilEndedAsync(fixture, run);
        var trace = await ExecutionTestHost.Invoke(executor, new GetAgentRunTraceRequest { RunId = run }, fixture.Authority);
        var nodes = trace.Nodes;
        Assert.Equal([(AiTraceNodeKind.Run, (int?)null, AiTraceStatus.Completed), (AiTraceNodeKind.Agent, null, AiTraceStatus.Completed),
            (AiTraceNodeKind.Attempt, null, AiTraceStatus.Interrupted), (AiTraceNodeKind.ModelCall, 1, AiTraceStatus.Completed),
            (AiTraceNodeKind.Tool, 1, AiTraceStatus.Completed), (AiTraceNodeKind.ModelCall, 2, AiTraceStatus.Interrupted),
            (AiTraceNodeKind.Attempt, null, AiTraceStatus.Completed), (AiTraceNodeKind.ModelCall, 2, AiTraceStatus.Completed)],
            nodes.Select(x => (x.Kind, x.StepNumber, x.Status)));
        Assert.Equal([AiAttemptOutcome.Interrupted, AiAttemptOutcome.Completed],
            nodes.Where(x => x.Kind == AiTraceNodeKind.Attempt).Select(x => x.AttemptOutcome!.Value));
        Assert.Equal("""{"query":"writer"}""", nodes[4].Arguments);
        Assert.Equal(AiTraceStatus.Completed,
            (await ExecutionTestHost.Invoke(executor, new ListAgentRunsRequest { Scope = AiTraceScope.Own }, fixture.Authority)).Runs.Single().Status);
        await using (var db = fixture.TenantDb())
            Assert.Equal((await db.AgentRuns.SingleAsync(Ct)).CostCommitted, nodes[0].TotalCost);
        Assert.Equal(nodes[3].Cost + nodes[5].Cost, nodes[2].TotalCost);

        var interrupted = await ExecutionTestHost.Invoke(executor, new GetAgentTraceNodeRequest { RunId = run, NodeId = nodes[5].NodeId }, fixture.Authority);
        Assert.Empty(interrupted.Entries!);
        var repeated = await ExecutionTestHost.Invoke(executor, new GetAgentTraceNodeRequest { RunId = run, NodeId = nodes[7].NodeId }, fixture.Authority);
        Assert.Equal("Recovered answer.", Assert.Single(repeated.Entries!).Text);
    }
}
