using Corfedo.Ai.Prompts;
using Corfedo.Ai.Execution.Completion;
using Corfedo.Ai.Execution.Leases;
using Corfedo.Ai.Execution.Writing;
using Corfedo.Contracts.Ai;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Tests.Execution.Completion;

/// <summary>An instance ending without a further step: a failed subagent and what it leaves behind.</summary>
[Trait("Category", "Integration")]
public sealed class CompleteAgentInstanceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A subagent that fails with its own subagent and a client call open cancels both: nothing keeps running or waiting for it, the run is
    // running again, a late client result is refused, and every reservation returns.
    [Fact]
    public async Task A_failed_subagent_cancels_its_subtree_and_resolves_its_open_waits()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        const string task = "Find the writer.", deeper = "Look deeper.";
        var grandchild = new ScriptedModel().Hold();
        var child = new ScriptedModel().Call((CoreTools.Delegate, new() { ["task"] = deeper }), (ExecutionTestHost.OpenEditor.Name, new() { ["path"] = "a" }));
        var model = new ScriptedModel().Call((CoreTools.Delegate, new() { ["task"] = task })).Answer("The subagent failed.")
            .Route(task, child).Route(deeper, grandchild);
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, clientTools: [ExecutionTestHost.OpenEditor])).RunId!.Value;
        await grandchild.HeldCallStarted.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        var root = await ExecutionTestHost.RootAsync(fixture);
        await ExecutionTestHost.UntilAsync(fixture, db => db.AgentInstances.AnyAsync(x => x.ParentInstanceId == root && x.State == AgentInstanceState.Awaiting, Ct),
            "awaiting subagent");

        // The subagent is failed by its owner, as after a deterministic failure of one of its core calls.
        AgentFence fence;
        await using (var db = fixture.TenantDb())
            fence = await ExecutionTestHost.HoldAsync(host, fixture, run, (await db.AgentInstances.SingleAsync(x => x.ParentInstanceId == root, Ct)).AgentInstanceId);
        Assert.Equal(AgentWriteResult.Committed, await ExecutionTestHost.System(host,
            new CompleteAgentInstance { Fence = fence, Outcome = AgentRunOutcome.Failed, FailureCategory = "internal" }));
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using var check = fixture.TenantDb();
        var ended = await check.AgentRuns.SingleAsync(Ct);
        Assert.Equal((AgentRunOutcome.Completed, 0), (ended.Outcome, ended.FinalCallsReserved));
        var instances = await check.AgentInstances.Where(x => x.AgentInstanceId != root).ToDictionaryAsync(x => x.AgentInstanceId, Ct);
        Assert.Equal(AgentInstanceState.Failed, instances[fence.AgentInstanceId].State);
        Assert.Equal(AgentInstanceState.Cancelled, Assert.Single(instances.Values, x => x.ParentInstanceId == fence.AgentInstanceId).State);
        var waits = await check.AgentWaits.Where(x => x.AgentInstanceId == fence.AgentInstanceId).ToListAsync(Ct);
        Assert.Equal(2, waits.Count);
        Assert.All(waits, x => Assert.Equal((AgentWaitState.Resolved, AgentWaitOutcome.Cancelled), (x.State, x.Outcome)));
        var statuses = (await check.AgentStreamEvents.OrderBy(x => x.Sequence).Select(x => x.Payload).ToListAsync(Ct)).OfType<RunStateChangedEvent>()
            .Select(x => x.Status).ToList();
        Assert.Equal(AgentRunStatus.Running, statuses[statuses.LastIndexOf(AgentRunStatus.WaitingForClient) + 1]);
        var client = waits.Single(x => x is ClientToolWait).ToolInvocationId;
        Assert.Equal(SubmitClientToolResultOutcome.Cancelled, (await ExecutionTestHost.Invoke(host,
            new SubmitClientToolResultsRequest { RunId = run, Results = [new() { ToolInvocationId = client, Result = "{}" }] }, fixture.Authority)).Outcomes.Single().Outcome);
        var delegated = await check.ToolInvocations.SingleAsync(x => x.AgentInstanceId == root, Ct);
        Assert.Equal("subagent_failed", delegated.ErrorCode);
    }
}
