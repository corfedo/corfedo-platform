using Corfedo.Ai.Prompts;
using Corfedo.Ai.Execution.Loop;
using Corfedo.Ai.Providers;
using Corfedo.Contracts.Ai;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;

namespace Corfedo.Ai.Tests.Execution.Loop;

/// <summary>The root agent's answer under an output schema: native constraint, validation, one repair call and structured_output_invalid.</summary>
[Trait("Category", "Integration")]
public sealed class AgentLoopStructuredOutputTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Schema = """{"type":"object","properties":{"files":{"type":"array","items":{"type":"string"},"minItems":1}},"required":["files"]}""";
    private static readonly AgentModelFacts Native = ScriptedModel.Facts with { StructuredOutput = true };

    // Calls that may call tools are not natively constrained; the subagent answers its parent freely and is not validated.
    [Fact]
    public async Task A_conforming_answer_completes_the_run_with_one_call_per_step()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        const string task = "Find the writer.";
        var child = new ScriptedModel().Answer("In src/writer.cs.");
        var model = new ScriptedModel { ModelFacts = Native }.Call((CoreTools.Delegate, new() { ["task"] = task })).Answer("""{"files":["src/writer.cs"]}""")
            .Route(task, child);
        var (run, db, completion) = await RunAsync(fixture, seeded, model);
        await using var _ = db;

        Assert.Equal(AgentRunOutcome.Completed, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
        Assert.All(model.Requests, x => Assert.Null(x.Options.ResponseFormat));
        Assert.Null(Assert.Single(child.Requests).Options.ResponseFormat);
        Assert.Contains("""{"type":"object","properties":{"files":""", model.Requests[0].Messages[0].Text);
        Assert.Equal(Schema, (await db.AgentRunCompositions.SingleAsync(Ct)).OutputSchema);
        Assert.Equal([ModelCallKind.Normal, ModelCallKind.Normal], await CallKindsAsync(db, run));
    }

    // The repair call carries the errors, allows no tool call and, where the model supports it, is natively constrained.
    [Fact]
    public async Task A_nonconforming_answer_is_repaired_once()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var model = new ScriptedModel { ModelFacts = Native }.Answer("The writer is in src/writer.cs.").Answer("""{"files":["src/writer.cs"]}""");
        var (run, db, completion) = await RunAsync(fixture, seeded, model);
        await using var _ = db;

        Assert.Equal(AgentRunOutcome.Completed, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
        Assert.Null(model.Requests[0].Options.ResponseFormat);
        var repair = model.Requests[1];
        Assert.Equal("answer", Assert.IsType<ChatResponseFormatJson>(repair.Options.ResponseFormat).SchemaName);
        Assert.Equal(ChatToolMode.None, repair.Options.ToolMode);
        Assert.Equal("The writer is in src/writer.cs.", repair.Messages[^2].Text);
        Assert.StartsWith("<runtime_note>Your answer does not conform to the output schema of this run:", repair.Messages[^1].Text);
        Assert.Equal([ModelCallKind.Normal, ModelCallKind.Repair], await CallKindsAsync(db, run));
        Assert.Equal(AgentInstanceState.Completed, (await db.AgentInstances.SingleAsync(Ct)).State);
        // The completion's answer is the repaired value, never the text that failed the schema.
        Assert.Equal(("""{"files":["src/writer.cs"]}""", true, 0), (completion.Answer, completion.Structured, completion.Citations.Count));
        Assert.Equal((200L, 40L, 2), (completion.Usage.InputTokens, completion.Usage.OutputTokens, completion.Usage.ModelCalls));
    }

    // Without native support only validation applies; an interrupted repair produced no answer and is asked again by the resumed attempt.
    [Fact]
    public async Task An_interrupted_repair_is_asked_again_after_recovery()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var model = new ScriptedModel().Answer("Not JSON.")
            .Fail(new AgentModelException("provider_unavailable", transient: true, "The provider is unavailable."))
            .Answer("""{"files":["src/writer.cs"]}""");
        var (run, db, completion) = await RunAsync(fixture, seeded, model);
        await using var _ = db;

        Assert.Equal(AgentRunOutcome.Completed, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
        Assert.All(model.Requests, x => Assert.Null(x.Options.ResponseFormat));
        Assert.Equal([ModelCallKind.Normal, ModelCallKind.Repair, ModelCallKind.Repair], await CallKindsAsync(db, run));
        Assert.Equal(model.Requests[1].Messages.Select(x => x.Text), model.Requests[2].Messages.Select(x => x.Text));
        var interrupted = await db.ModelCalls.Where(x => x.Kind == ModelCallKind.Repair).OrderBy(x => x.AdmittedAt).FirstAsync(Ct);
        Assert.Equal(ModelCallState.Interrupted, interrupted.State);
        // The interrupted call is charged at its estimate, apart from the settled calls' cost.
        var settled = await db.ModelCalls.Where(x => x.State == ModelCallState.Settled).SumAsync(x => x.Cost ?? 0, Ct);
        Assert.Equal((3, interrupted.CostEstimate, settled), (completion.Usage.ModelCalls, completion.Usage.EstimatedCost, completion.Usage.ReportedCost));
    }

    [Fact]
    public async Task A_repaired_answer_that_still_does_not_conform_fails_the_run()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var model = new ScriptedModel().Answer("""{"files":[]}""").Answer("""{"paths":["src/writer.cs"]}""");
        var (run, db, completion) = await RunAsync(fixture, seeded, model);
        await using var _ = db;

        var ended = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((AgentRunOutcome.StructuredOutputInvalid, "structured_output_invalid", 0), (ended.Outcome, ended.FailureCategory, ended.FinalCallsReserved));
        Assert.Contains("At /files", model.Requests[1].Messages[^1].Text);
        Assert.Equal([ModelCallKind.Normal, ModelCallKind.Repair], await CallKindsAsync(db, run));
        Assert.All(await db.ModelCalls.ToListAsync(Ct), x => Assert.Equal(ModelCallState.Settled, x.State));
        Assert.Equal(AgentInstanceState.Failed, (await db.AgentInstances.SingleAsync(Ct)).State);
        Assert.Null(completion.Answer);
    }

    // The repair call needs a normal call's room: with the budget's last call reserved for the root's final call, none is admitted.
    [Fact]
    public async Task Without_budget_for_a_repair_call_the_run_fails_after_the_first_answer()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var model = new ScriptedModel().Answer("Not JSON.");
        var (run, db, completion) = await RunAsync(fixture, seeded, model, new() { ModelCallBudget = 2 });
        await using var _ = db;

        var ended = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((AgentRunOutcome.StructuredOutputInvalid, 1), (ended.Outcome, ended.ModelCallsAdmitted));
        Assert.Single(model.Requests);
        Assert.Equal([ModelCallKind.Normal], await CallKindsAsync(db, run));
    }

    // A budget-limited final answer is never repaired: the repair would need a normal call.
    [Fact]
    public async Task A_nonconforming_final_call_answer_fails_the_run_without_a_repair()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var model = new ScriptedModel().Answer("Not JSON.");
        var (run, db, completion) = await RunAsync(fixture, seeded, model, new() { ModelCallBudget = 1 });
        await using var _ = db;

        var ended = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((AgentRunOutcome.StructuredOutputInvalid, 1, 0), (ended.Outcome, ended.ModelCallsAdmitted, ended.FinalCallsReserved));
        Assert.Equal([ModelCallKind.Final], await CallKindsAsync(db, run));
    }

    // A run that reaches its deadline completes deadline-limited only with a conforming answer; here the repair is still in flight.
    [Fact]
    public async Task A_deadline_before_the_repair_ends_the_run_as_structured_output_invalid()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var repairing = new TaskCompletionSource();
        var model = new ScriptedModel().Answer("Not JSON.").Hold(started: repairing.SetResult);
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, outputSchema: Schema)).RunId!.Value;
        await repairing.Task.WaitAsync(Ct);
        await using (var expired = fixture.TenantDb())
            await expired.Database.ExecuteSqlInterpolatedAsync($"UPDATE ai.runs SET \"Deadline\" = clock_timestamp() - interval '1 second' WHERE \"Id\" = {run}", Ct);
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using var db = fixture.TenantDb();
        var ended = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal((AgentRunOutcome.StructuredOutputInvalid, "structured_output_invalid"), (ended.Outcome, ended.FailureCategory));
        Assert.Equal(AgentInstanceState.TimedOut, (await db.AgentInstances.SingleAsync(Ct)).State);
    }

    // The run, a context to read it and the completion of its terminal watch snapshot.
    private static async Task<(Guid Run, Corfedo.Data.Context.CorfedoDbContext Db, AiRunCompletion Completion)> RunAsync(
        Corfedo.Testing.Identity.IdentityFixture fixture, AiTestData.Seeded seeded, ScriptedModel model, AiRunLimits? limits = null)
    {
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, limits, outputSchema: Schema)).RunId!.Value;
        await ExecutionTestHost.UntilEndedAsync(fixture, run);
        var snapshot = await ExecutionTestHost.Watch(host, new() { RunId = run }, fixture.Authority, Ct).FirstAsync(Ct);
        return (run, fixture.TenantDb(), snapshot.Snapshot!.Completion!);
    }

    private static Task<List<ModelCallKind>> CallKindsAsync(Corfedo.Data.Context.CorfedoDbContext db, Guid run) =>
        db.ModelCalls.Where(x => x.RunId == run && x.AgentInstanceId == db.AgentInstances.Single(i => i.ParentInvocationId == null).AgentInstanceId)
            .OrderBy(x => x.AdmittedAt).Select(x => x.Kind).ToListAsync(Ct);
}
