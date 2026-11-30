using Corfedo.Ai.Execution.Recovery;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Ai;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Ai.Tests.Runs.Tools;

/// <summary>Submission of client tool results: binding to the run's actor and connection, idempotency, expiry, cancellation and races.</summary>
[Trait("Category", "Integration")]
public sealed class SubmitClientToolResultsHandlerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    // The hosts pause deadline recovery (deadlineRecovery: false), so expired waits stay open until the test expires them.

    [Fact]
    public async Task Submissions_are_bound_to_the_run_s_connection_and_resolve_a_call_once()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var tool = ExecutionTestHost.OpenEditor.Name;
        var model = new ScriptedModel().Call((tool, new() { ["path"] = "a" })).Call((tool, new() { ["path"] = "b" })).Answer("Opened.");
        using var host = await ExecutionTestHost.StartAsync(fixture, model, deadlineRecovery: false);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, clientTools: [ExecutionTestHost.OpenEditor])).RunId!.Value;
        var first = await OpenCallAsync(fixture, step: 1);

        Assert.Equal(SubmitClientToolResultOutcome.Invalid, await SubmitAsync(host, fixture, run, first, "not json"));
        Assert.Equal(SubmitClientToolResultOutcome.Invalid, await SubmitAsync(host, fixture, run, first, $"\"{new string('x', 64 * 1024)}\""));
        // Another connection of the same actor, another run's ID and an unknown call are not disclosed.
        Assert.Equal(SubmitClientToolResultOutcome.NotFound, await SubmitAsync(host, fixture, run, first, "{}", fixture.Authority with { ContinuityId = Guid.NewGuid() }));
        Assert.Equal(SubmitClientToolResultOutcome.NotFound, await SubmitAsync(host, fixture, Guid.NewGuid(), first, "{}"));
        Assert.Equal(SubmitClientToolResultOutcome.NotFound, await SubmitAsync(host, fixture, run, Guid.NewGuid(), "{}"));

        Assert.Equal(SubmitClientToolResultOutcome.Accepted, await SubmitAsync(host, fixture, run, first, """{"line":1}"""));
        Assert.Equal(SubmitClientToolResultOutcome.AlreadyResolved, await SubmitAsync(host, fixture, run, first, """{"line":1}"""));
        Assert.Equal(SubmitClientToolResultOutcome.Conflict, await SubmitAsync(host, fixture, run, first, """{"line":2}"""));
        Assert.Equal(SubmitClientToolResultOutcome.Conflict, await SubmitAsync(host, fixture, run, first, """{"line":1}""", isError: true));

        // The next call's wait passes its deadline before the sweep expires it, then the run is cancelled.
        var second = await OpenCallAsync(fixture, step: 2);
        await using (var db = fixture.TenantDb())
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE ai.waits SET \"Deadline\" = clock_timestamp() - interval '1 second' WHERE \"ToolInvocationId\" = {second}", Ct);
        Assert.Equal(SubmitClientToolResultOutcome.Expired, await SubmitAsync(host, fixture, run, second, "{}"));
        Assert.Equal(CancelAgentRunOutcome.Cancelled, (await ExecutionTestHost.Invoke(host, new CancelAgentRunRequest { RunId = run }, fixture.Authority)).Outcome);
        Assert.Equal(SubmitClientToolResultOutcome.Cancelled, await SubmitAsync(host, fixture, run, second, "{}"));

        await using var ended = fixture.TenantDb();
        var wait = Assert.IsType<ClientToolWait>(await ended.AgentWaits.SingleAsync(x => x.ToolInvocationId == first, Ct));
        Assert.Equal(("""{"line":1}""", AgentWaitOutcome.Result, 32), (wait.Result, wait.Outcome, wait.ResultHash!.Length));
        Assert.Equal("""{"line":1}""", (await ended.AgentTranscript.OfType<TranscriptToolResult>().SingleAsync(x => x.ToolInvocationId == first, Ct)).Content);
        Assert.Empty(await ended.EvidenceOccurrences.ToListAsync(Ct));
    }

    private static readonly Guid Unknown = Guid.NewGuid();

    // Results address the conversation; the run is resolved from the calls, a request may answer some of them, and a repeat after the run
    // completed reaches the same run even when the conversation has a newer one.
    [Fact]
    public async Task Results_addressed_by_conversation_resolve_their_run_from_the_calls()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var tool = ExecutionTestHost.OpenEditor.Name;
        var model = new ScriptedModel().Call((tool, new() { ["path"] = "a" }), (tool, new() { ["path"] = "b" })).Answer("Opened both.")
            .Call((tool, new() { ["path"] = "c" }));
        using var host = await ExecutionTestHost.StartAsync(fixture, model, deadlineRecovery: false);
        var started = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, clientTools: [ExecutionTestHost.OpenEditor]);
        var (run, conversation) = (started.RunId!.Value, started.ConversationId!.Value);
        await ExecutionTestHost.UntilAsync(fixture, db => db.AgentInstances.AnyAsync(x => x.State == AgentInstanceState.Awaiting, Ct), "awaiting");
        Guid[] calls;
        await using (var db = fixture.TenantDb())
            calls = await db.ToolInvocations.OrderBy(x => x.Ordinal).Select(x => x.ToolInvocationId).ToArrayAsync(Ct);
        var (a, b) = (calls[0], calls[1]);

        Assert.Equal([(a, SubmitClientToolResultOutcome.Accepted), (Guid.Empty, SubmitClientToolResultOutcome.NotFound)],
            Outcomes(await SubmitAsync(conversation, (a, "{}"), (Unknown, "{}"))));
        Assert.Equal(AgentInstanceState.Awaiting, await StateAsync());
        Assert.Equal([(b, SubmitClientToolResultOutcome.Accepted), (a, SubmitClientToolResultOutcome.AlreadyResolved)],
            Outcomes(await SubmitAsync(conversation, (b, "{}"), (a, "{}"))));
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        // Another conversation finds none of the calls; the next run's open call and an earlier run's call in one request are rejected.
        Assert.Null((await SubmitAsync(Guid.NewGuid(), (a, "{}"))).RunId);
        var next = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, clientTools: [ExecutionTestHost.OpenEditor], conversation: conversation)).RunId!.Value;
        await ExecutionTestHost.UntilAsync(fixture, db => db.AgentInstances.AnyAsync(x => x.RunId == next && x.State == AgentInstanceState.Awaiting, Ct), "awaiting");
        Guid c;
        await using (var db = fixture.TenantDb())
            c = await db.ToolInvocations.Where(x => x.RunId == next).Select(x => x.ToolInvocationId).SingleAsync(Ct);
        Assert.Equal(FailureCode.InvalidArgument, (await Assert.ThrowsAsync<OperationFailure>(() => SubmitAsync(conversation, (a, "{}"), (c, "{}")))).Code);
        Assert.Equal([(a, SubmitClientToolResultOutcome.AlreadyResolved)], Outcomes(await SubmitAsync(conversation, (a, "{}"))));

        async Task<SubmitClientToolResultsResponse> SubmitAsync(Guid conversation, params (Guid Call, string Result)[] results) =>
            await ExecutionTestHost.Invoke(host, new SubmitClientToolResultsRequest
            {
                ConversationId = conversation, Results = [.. results.Select(x => new AiClientToolResult { ToolInvocationId = x.Call, Result = x.Result })]
            }, fixture.Authority);
        // The outcomes of a response of the first run, with an unknown call compared by outcome only.
        (Guid, SubmitClientToolResultOutcome)[] Outcomes(SubmitClientToolResultsResponse response)
        {
            Assert.Equal(run, response.RunId);
            return [.. response.Outcomes.Select(x => (x.ToolInvocationId == Unknown ? Guid.Empty : x.ToolInvocationId, x.Outcome))];
        }
        async Task<AgentInstanceState> StateAsync()
        {
            await using var db = fixture.TenantDb();
            return await db.AgentInstances.Where(x => x.RunId == run).Select(x => x.State).SingleAsync(Ct);
        }
    }

    // A result submitted as the wait's deadline passes and the sweep's expiry resolve the wait once between them.
    [Fact]
    public async Task A_result_racing_the_wait_s_expiry_resolves_it_once()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var model = new ScriptedModel().Call((ExecutionTestHost.OpenEditor.Name, new() { ["path"] = "a" })).Answer("Done.");
        using var host = await ExecutionTestHost.StartAsync(fixture, model, deadlineRecovery: false);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile, clientTools: [ExecutionTestHost.OpenEditor])).RunId!.Value;
        var call = await OpenCallAsync(fixture, step: 1);
        Guid wait;
        await using (var db = fixture.TenantDb())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE ai.waits SET \"Deadline\" = clock_timestamp() + interval '200 milliseconds' WHERE \"ToolInvocationId\" = {call}", Ct);
            wait = await db.AgentWaits.Where(x => x.ToolInvocationId == call).Select(x => x.WaitId).SingleAsync(Ct);
        }

        var submitted = Task.Run(async () =>
        {
            await Task.Delay(200, Ct);
            return await SubmitAsync(host, fixture, run, call, "{}");
        }, Ct);
        var expired = Task.Run(async () =>
        {
            while (!submitted.IsCompleted)
                if (await ExecutionTestHost.System(host, new ExpireAgentWait { TenantId = fixture.Tenant, RunId = run, WaitId = wait })) return true;
            return false;
        }, Ct);
        var (outcome, expiry) = (await submitted, await expired);
        Assert.True(outcome == SubmitClientToolResultOutcome.Accepted != expiry, $"{outcome} with expiry {expiry}");
        Assert.Equal(outcome == SubmitClientToolResultOutcome.Accepted ? SubmitClientToolResultOutcome.Accepted : SubmitClientToolResultOutcome.Expired, outcome);
        await ExecutionTestHost.UntilEndedAsync(fixture, run);

        await using var ended = fixture.TenantDb();
        Assert.Equal(expiry ? AgentWaitOutcome.TimedOut : AgentWaitOutcome.Result, (await ended.AgentWaits.SingleAsync(Ct)).Outcome);
        Assert.Single(await ended.AgentTranscript.OfType<TranscriptToolResult>().ToListAsync(Ct));
        Assert.Equal(AgentRunOutcome.Completed, (await ended.AgentRuns.SingleAsync(Ct)).Outcome);
    }

    private static async Task<Guid> OpenCallAsync(IdentityFixture fixture, int step)
    {
        await ExecutionTestHost.UntilAsync(fixture, db => db.AgentInstances.AnyAsync(x => x.State == AgentInstanceState.Awaiting, Ct), "awaiting");
        await using var db = fixture.TenantDb();
        return await db.ToolInvocations.Where(x => x.StepNumber == step).Select(x => x.ToolInvocationId).SingleAsync(Ct);
    }

    private static async Task<SubmitClientToolResultOutcome> SubmitAsync(IHost host, IdentityFixture fixture, Guid run, Guid invocation, string result,
        Corfedo.Contracts.Execution.InvocationAuthority? authority = null, bool isError = false) =>
        (await ExecutionTestHost.Invoke(host, new SubmitClientToolResultsRequest { RunId = run, Results = [new() { ToolInvocationId = invocation, Result = result, IsError = isError }] },
            authority ?? fixture.Authority)).Outcomes.Single().Outcome;
}
