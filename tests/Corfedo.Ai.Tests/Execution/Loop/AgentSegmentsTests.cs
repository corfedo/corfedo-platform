using Corfedo.Ai.Files.Tools;
using Corfedo.Ai.Prompts;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Ai.Providers;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace Corfedo.Ai.Tests.Execution.Loop;

/// <summary>Context segments: a request over the threshold continues in a new segment, and a context that cannot fit ends the instance.</summary>
[Trait("Category", "Integration")]
public sealed class AgentSegmentsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A threshold of 8,000 tokens at the profile's 50%.
    private static readonly AgentModelFacts Small = new() { ContextWindow = 16_000, MaximumOutputTokens = 500 };

    // The window is sized for the prompt and tools without run_script, whose declarations alone take a quarter of it, and without the file
    // tools and their prompt section.
    private static readonly string[] Tools = [.. CoreTools.ProfileTools.Where(x => x != CoreTools.RunScript && x != FileTools.ProfileSwitch)];

    // The reported input of the previous call plus the turn's results cross the threshold; the next request is the system prompt and one
    // segment message with the task, the work log and the latest turn, under the same tools.
    [Fact]
    public async Task A_request_over_the_threshold_continues_in_a_segment_without_earlier_tool_pairs()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture, tools: Tools);
        var model = new ScriptedModel { ModelFacts = Small }.Call(7_990, (CoreTools.SearchCode, new() { ["query"] = "index" })).Answer("Done.");
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using var db = fixture.TenantDb();
        Assert.Equal(AgentRunOutcome.Completed, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
        var (first, second) = (model.Requests[0], model.Requests[1]);
        Assert.Equal([ChatRole.System, ChatRole.User], second.Messages.Select(x => x.Role));
        Assert.Equal(first.Messages[0].Text, second.Messages[0].Text);
        Assert.Equal(first.Options.Tools!.Select(x => x.Name), second.Options.Tools!.Select(x => x.Name));
        var segment = second.Messages[1].Text;
        Assert.StartsWith("<run_context>", segment);
        Assert.Contains("</run_context>\n<context_segment>", segment);
        Assert.Contains("<task>Where is the index built?</task>", segment);
        Assert.Contains("""[step 1] search_code {"query":"index"} → """, segment);
        Assert.Contains("<assistant_text>Looking.</assistant_text>", segment);
        Assert.Contains("""<tool_result tool="search_code">""", segment);
        Assert.DoesNotContain(second.Messages.SelectMany(x => x.Contents), x => x is FunctionCallContent or FunctionResultContent);

        // The transcript keeps every entry and appends the marker and the segment message after the turn's result.
        var transcript = await db.AgentTranscript.OrderBy(x => x.Ordinal).ToListAsync(Ct);
        var marker = transcript.FindIndex(x => x is TranscriptSegmentStarted);
        Assert.IsType<TranscriptToolResult>(transcript[marker - 1]);
        Assert.Equal((1, segment), (transcript[marker].StepNumber, Assert.IsType<TranscriptUserInput>(transcript[marker + 1]).Text));
        Assert.Equal(AgentRequests.Project(first.Messages[0].Text, transcript, null).Select(x => x.Text).Take(2), second.Messages.Select(x => x.Text));
    }

    [Fact]
    public async Task A_root_whose_task_cannot_fit_fails_the_run_with_context_exhausted()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture, tools: Tools);
        var model = new ScriptedModel { ModelFacts = Small };
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, text: string.Concat(Enumerable.Repeat("Where is it? ", 1_200))))
            .RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using var db = fixture.TenantDb();
        var ended = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((AgentRunOutcome.ContextExhausted, "context_exhausted"), (ended.Outcome, ended.FailureCategory));
        var root = await db.AgentInstances.SingleAsync(Ct);
        Assert.Equal((AgentInstanceState.Failed, "context_exhausted"), (root.State, root.FailureCategory));
        Assert.Empty(model.Requests);
    }

    // The subagent fails before any call; its parent receives subagent_failed with the code and answers.
    [Fact]
    public async Task A_subagent_whose_task_cannot_fit_gives_its_parent_subagent_failed()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture, tools: Tools);
        var task = string.Concat(Enumerable.Repeat("Read every file. ", 900));
        var child = new ScriptedModel();
        var model = new ScriptedModel { ModelFacts = Small }.Call((CoreTools.Delegate, new() { ["task"] = task })).Answer("The subagent failed.").Route(task, child);
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using var db = fixture.TenantDb();
        Assert.Equal(AgentRunOutcome.Completed, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
        var subagent = await db.AgentInstances.SingleAsync(x => x.ParentInvocationId != null, Ct);
        Assert.Equal((AgentInstanceState.Failed, "context_exhausted"), (subagent.State, subagent.FailureCategory));
        Assert.Empty(child.Requests);
        var result = await db.AgentTranscript.OfType<TranscriptToolResult>().SingleAsync(x => x.ToolInvocationId == subagent.ParentInvocationId, Ct);
        Assert.True(result.IsError);
        Assert.Contains("subagent_failed", result.Content);
        Assert.Contains("context_exhausted", result.Content);
    }
}
