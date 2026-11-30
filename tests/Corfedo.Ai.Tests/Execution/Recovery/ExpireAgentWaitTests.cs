using System.Text.Json;
using Corfedo.Ai.Prompts;
using Corfedo.Contracts.Ai;
using Corfedo.Data.Entities.Ai;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Tests.Execution.Recovery;

/// <summary>The recovery sweep expiring open waits: an unresponsive client and a subagent that does not finish in time.</summary>
[Trait("Category", "Integration")]
public sealed class ExpireAgentWaitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // An expired client call answers client_unresponsive and fails the run's later client calls at once, until the caller submits an
    // accepted result for a call that is still open. Split, the executor hosts AI Executor alone and the client reaches AI API over gRPC.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_expired_client_call_makes_the_client_unresponsive_until_an_accepted_result(bool split)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var tool = ExecutionTestHost.OpenEditor.Name;
        var model = new ScriptedModel()
            .Call((tool, new() { ["path"] = "a" }), (tool, new() { ["path"] = "b" }))
            .Call((tool, new() { ["path"] = "c" }))
            .Call((tool, new() { ["path"] = "d" }))
            .Answer("The editor did not respond.");
        await using var hosts = await RunHosts.StartAsync(fixture, split, model);
        var run = (await hosts.StartRunAsync(seeded.Profile, [ExecutionTestHost.OpenEditor])).RunId!.Value;

        var (a, b) = await OpenCallsAsync(fixture, step: 1, count: 2);
        await ExpireAsync(fixture, a);
        await ExecutionTestHost.UntilAsync(fixture, db => db.AgentWaits.AnyAsync(x => x.ToolInvocationId == a && x.State == AgentWaitState.Resolved, Ct), "expiry");
        Assert.Equal(SubmitClientToolResultOutcome.Accepted, (await hosts.Api.InvokeAsync(
            new SubmitClientToolResultsRequest { RunId = run, Results = [new() { ToolInvocationId = b, Result = "{}" }] }, fixture.Authority, Ct)).Outcomes.Single().Outcome);
        // The accepted result after the expiry lets the next call be requested; its expiry makes the client unresponsive again.
        var (c, _) = await OpenCallsAsync(fixture, step: 2, count: 1);
        await ExpireAsync(fixture, c);
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using var db = fixture.TenantDb();
        Assert.Equal(AgentRunOutcome.Completed, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
        var calls = await db.ToolInvocations.OrderBy(x => x.StepNumber).ThenBy(x => x.Ordinal).ToListAsync(Ct);
        Assert.Equal(["client_unresponsive", null, "client_unresponsive", "client_unresponsive"], calls.Select(x => x.ErrorCode));
        var waits = await db.AgentWaits.ToDictionaryAsync(x => x.ToolInvocationId, Ct);
        Assert.Equal((AgentWaitOutcome.TimedOut, AgentWaitOutcome.Result, AgentWaitOutcome.TimedOut), (waits[a].Outcome, waits[b].Outcome, waits[c].Outcome));
        // The last call failed without being requested.
        Assert.False(waits.ContainsKey(calls[3].ToolInvocationId));
        Assert.Equal(3, (await db.AgentStreamEvents.Select(x => x.Payload).ToListAsync(Ct)).OfType<WaitStartedEvent>().Count());
        var results = await db.AgentTranscript.OfType<TranscriptToolResult>().ToDictionaryAsync(x => x.ToolInvocationId, Ct);
        Assert.All(new[] { a, c, calls[3].ToolInvocationId }, x => Assert.True(results[x].IsError));
        Assert.Equal("{}", results[b].Content);
    }

    // A subagent past its wait's deadline is cancelled with its own subagents; the parent receives subagent_timed_out with the subagent's
    // last committed text and continues.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_expired_subagent_wait_cancels_the_subtree_and_the_parent_continues(bool split)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        const string task = "Find the index writer.", deeper = "Look deeper.";
        var grandchild = new ScriptedModel().Hold();
        var child = new ScriptedModel().Call((CoreTools.Delegate, new() { ["task"] = deeper })).Hold();
        var model = new ScriptedModel().Call((CoreTools.Delegate, new() { ["task"] = task })).Answer("The subagent ran out of time.")
            .Route(task, child).Route(deeper, grandchild);
        await using var hosts = await RunHosts.StartAsync(fixture, split, model, ExecutionTestHost.Fast with { SubagentWait = TimeSpan.FromSeconds(3) });
        var run = (await hosts.StartRunAsync(seeded.Profile)).RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using var db = fixture.TenantDb();
        var ended = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((AgentRunOutcome.Completed, 0), (ended.Outcome, ended.FinalCallsReserved));
        var root = await ExecutionTestHost.RootAsync(fixture);
        Assert.All(await db.AgentInstances.Where(x => x.AgentInstanceId != root).ToListAsync(Ct), x => Assert.Equal(AgentInstanceState.Cancelled, x.State));
        var call = await db.ToolInvocations.SingleAsync(x => x.AgentInstanceId == root, Ct);
        Assert.Equal((ToolInvocationState.Failed, "subagent_timed_out"), (call.State, call.ErrorCode));
        Assert.Equal(AgentWaitOutcome.TimedOut, (await db.AgentWaits.SingleAsync(x => x.ToolInvocationId == call.ToolInvocationId, Ct)).Outcome);
        Assert.All(await db.AgentWaits.ToListAsync(Ct), x => Assert.Equal(AgentWaitState.Resolved, x.State));
        // The cancelled subagent's own delegation is completed as cancelled.
        var cancelled = await db.ToolInvocations.SingleAsync(x => x.AgentInstanceId != root, Ct);
        Assert.Equal((ToolInvocationState.Failed, "cancelled"), (cancelled.State, cancelled.ErrorCode));
        Assert.Contains((await db.AgentStreamEvents.Select(x => x.Payload).ToListAsync(Ct)).OfType<ToolCompletedEvent>(),
            x => x.ToolInvocationId == cancelled.ToolInvocationId && x.ErrorCode == "cancelled");
        var result = await db.AgentTranscript.OfType<TranscriptToolResult>().SingleAsync(x => x.ToolInvocationId == call.ToolInvocationId, Ct);
        using var content = JsonDocument.Parse(result.Content);
        Assert.Equal(("subagent_timed_out", "Looking."), (content.RootElement.GetProperty("code").GetString(), content.RootElement.GetProperty("partial_answer").GetString()));
    }

    // A forked subagent's transcript starts with its parent's entries; its partial answer is only text it wrote itself.
    [Fact]
    public async Task An_expired_forked_subagent_without_text_of_its_own_returns_no_partial_answer()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        const string task = "Check the reader.";
        var child = new ScriptedModel().Hold();
        var model = new ScriptedModel().Call((CoreTools.SearchCode, new() { ["query"] = "index" }))
            .Call((CoreTools.Delegate, new() { ["task"] = task, ["mode"] = "fork" })).Answer("The subagent ran out of time.").Route(task, child);
        using var host = await ExecutionTestHost.StartAsync(fixture, model, options: ExecutionTestHost.Fast with { SubagentWait = TimeSpan.FromSeconds(3) });
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using var db = fixture.TenantDb();
        var ended = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((AgentRunOutcome.Completed, 0), (ended.Outcome, ended.FinalCallsReserved));
        var call = await db.ToolInvocations.SingleAsync(x => x.Name == CoreTools.Delegate, Ct);
        var result = await db.AgentTranscript.OfType<TranscriptToolResult>().SingleAsync(x => x.ToolInvocationId == call.ToolInvocationId, Ct);
        using var content = JsonDocument.Parse(result.Content);
        Assert.Equal("subagent_timed_out", content.RootElement.GetProperty("code").GetString());
        Assert.False(content.RootElement.TryGetProperty("partial_answer", out _));
    }

    private static async Task<(Guid, Guid)> OpenCallsAsync(IdentityFixture fixture, int step, int count)
    {
        await ExecutionTestHost.UntilAsync(fixture, async db => await db.AgentWaits.CountAsync(x => db.ToolInvocations.Any(t => t.ToolInvocationId == x.ToolInvocationId
            && t.StepNumber == step), Ct) == count, $"client calls of step {step}");
        await using var db = fixture.TenantDb();
        var calls = await db.ToolInvocations.Where(x => x.StepNumber == step).OrderBy(x => x.Ordinal).Select(x => x.ToolInvocationId).ToListAsync(Ct);
        return (calls[0], calls.Count > 1 ? calls[1] : Guid.Empty);
    }

    // Moves a call's deadline into the past; the sweep expires it.
    private static async Task ExpireAsync(IdentityFixture fixture, Guid invocation)
    {
        await using var db = fixture.TenantDb();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE ai.waits SET \"Deadline\" = clock_timestamp() - interval '1 second' WHERE \"ToolInvocationId\" = {invocation}", Ct);
    }
}
