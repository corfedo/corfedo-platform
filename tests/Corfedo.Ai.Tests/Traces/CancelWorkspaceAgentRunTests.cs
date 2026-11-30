using Corfedo.Ai.Execution.Admission;
using Corfedo.Ai.Execution.Leases;
using Corfedo.Ai.Execution.Writing;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Ai;
using Corfedo.Runtime.Audit;
using Corfedo.Testing.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;

namespace Corfedo.Ai.Tests.Traces;

/// <summary>An administrator's cancel ends any unfinished run the Every run scope shows, at once and whatever its channel.</summary>
[Trait("Category", "Integration")]
public sealed class CancelWorkspaceAgentRunTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Another member's queued run ends as cancelled whichever channel started its conversation, with the administrator as requester; the
    // trace names them. A repeat finds the run ended.
    [Theory]
    [InlineData(ConversationSource.Web, AgentRunOrigin.Browser)]
    [InlineData(ConversationSource.Api, AgentRunOrigin.Api)]
    [InlineData(ConversationSource.Mcp, AgentRunOrigin.Mcp)]
    [InlineData(ConversationSource.Slack, AgentRunOrigin.Integration)]
    public async Task Another_member_s_run_of_any_channel_ends_as_cancelled(ConversationSource source, AgentRunOrigin origin)
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var run = await MemberRunAsync(host, fixture, seeded.Profile);
        await using (var db = fixture.TenantDb())
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE ai.conversations SET \"Source\" = {(int)source} WHERE \"ConversationId\" = (SELECT \"ConversationId\" FROM ai.runs WHERE \"Id\" = {run})", Ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE ai.runs SET \"Origin\" = {(int)origin} WHERE \"Id\" = {run}", Ct);
        }
        await EveryRunAsync(host, fixture);

        Assert.Equal(CancelAgentRunOutcome.Cancelled, (await Cancel(host, run, fixture.Authority)).Outcome);
        Assert.Equal(CancelAgentRunOutcome.AlreadyEnded, (await Cancel(host, run, fixture.Authority)).Outcome);
        await using (var db = fixture.TenantDb())
        {
            var ended = await db.AgentRuns.SingleAsync(Ct);
            Assert.Equal((AgentRunOutcome.Cancelled, fixture.Actor, 0), (ended.Outcome, ended.CancellationRequestedBy, ended.FinalCallsReserved));
            Assert.Equal(AgentInstanceState.Cancelled, (await db.AgentInstances.SingleAsync(Ct)).State);
            Assert.Equal(0, await ExecutionTestHost.DueAsync(host, db));
            var audited = await db.AuditEvents.SingleAsync(x => x.Action == AuditActions.AiRunCancelRequested.Name, Ct);
            Assert.Equal(fixture.Actor, audited.ActorId);
        }
        string? name;
        await using (var db = fixture.TenantDb())
            name = await db.Memberships.Where(x => x.ActorId == fixture.Actor).Select(x => x.DisplayName).SingleAsync(Ct);
        var trace = (await ExecutionTestHost.Invoke(host, new GetAgentRunTraceRequest { RunId = run, Scope = AiTraceScope.All }, fixture.Authority)).Run;
        Assert.Equal((AiTraceStatus.Cancelled, fixture.Actor, name, true),
            (trace.Status, trace.CancellationRequestedBy, trace.CancellationRequestedByName, trace.CancellationRequestedAt is not null));
    }

    // A running instance ends without waiting for its holder: its admitted call is charged at its estimate, and the holder's later writes
    // are rejected.
    [Fact]
    public async Task A_running_instance_ends_at_once_and_its_holder_s_later_writes_are_rejected()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var run = await MemberRunAsync(host, fixture, seeded.Profile);
        var instance = await ExecutionTestHost.RootAsync(fixture);
        var holder = (await ExecutionTestHost.ClaimAsync(host, fixture, instance))!;
        var admitted = await ExecutionTestHost.System(host, new AdmitModelCall
        {
            Fence = holder.Fence, StepNumber = 1, Model = holder.Model, ProviderConnectionId = seeded.Connection, EstimatedInputTokens = 1000,
            MaximumOutputTokens = 1000
        });
        Assert.Equal(ModelCallDecision.Normal, admitted.Decision);
        await EveryRunAsync(host, fixture);

        Assert.Equal(CancelAgentRunOutcome.Cancelled, (await Cancel(host, run, fixture.Authority)).Outcome);
        await using (var db = fixture.TenantDb())
        {
            var ended = await db.AgentRuns.SingleAsync(Ct);
            var call = await db.ModelCalls.SingleAsync(Ct);
            Assert.Equal((AgentRunOutcome.Cancelled, 0m, call.CostEstimate), (ended.Outcome, ended.CostReserved, ended.CostCommitted));
            Assert.Equal(ModelCallState.Interrupted, call.State);
            Assert.Equal(AgentInstanceState.Cancelled, (await db.AgentInstances.SingleAsync(Ct)).State);
            Assert.Equal(AgentAttemptOutcome.Cancelled, (await db.AgentInstanceAttempts.SingleAsync(Ct)).Outcome);
            var payloads = await db.AgentStreamEvents.OrderBy(x => x.Sequence).Select(x => x.Payload).ToListAsync(Ct);
            Assert.Equivalent(new RunCompletedEvent { Outcome = AgentRunOutcome.Cancelled }, payloads[^1], strict: true);
        }

        Assert.Equal(AgentWriteResult.Lost, await ExecutionTestHost.System(host,
            new CommitAgentWrites { Fence = holder.Fence, Writes = [new AgentTextWrite { StepNumber = 1, Text = "late" }] }));
        await using (var db = fixture.TenantDb())
            Assert.Equal(0, await db.AgentTranscript.CountAsync(x => x.StepNumber > 0, Ct));
    }

    // A run waiting for a client tool result ends, and its wait is cancelled.
    [Fact]
    public async Task A_run_waiting_for_a_client_ends_and_its_wait_is_cancelled()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var model = new ScriptedModel().Call((ExecutionTestHost.OpenEditor.Name, new() { ["path"] = "src/a.cs" })).Hold();
        using var host = await ExecutionTestHost.StartAsync(fixture, model);
        var run = (await ExecutionTestHost.Invoke(host, new StartAgentRunRequest
        {
            ClientMessageId = Guid.NewGuid(), Text = "Open the file", ProfileId = seeded.Profile, ClientTools = [ExecutionTestHost.OpenEditor]
        }, Member(fixture))).RunId!.Value;
        await ExecutionTestHost.UntilAsync(fixture, db => db.AgentWaits.AnyAsync(x => x.State == AgentWaitState.Open, Ct), "open client wait");
        await ExecutionTestHost.UntilAsync(fixture, db => db.AgentInstances.AllAsync(x => x.State == AgentInstanceState.Awaiting, Ct), "awaiting instance");
        await EveryRunAsync(host, fixture);

        Assert.Equal(CancelAgentRunOutcome.Cancelled, (await Cancel(host, run, fixture.Authority)).Outcome);
        await using var db = fixture.TenantDb();
        Assert.Equal(AgentRunOutcome.Cancelled, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
        var wait = await db.AgentWaits.SingleAsync(Ct);
        Assert.Equal((AgentWaitState.Resolved, (AgentWaitOutcome?)AgentWaitOutcome.Cancelled), (wait.State, wait.Outcome));
        Assert.Equal(AgentInstanceState.Cancelled, (await db.AgentInstances.SingleAsync(Ct)).State);
    }

    // A run whose instance was given back and waits out the recovery backoff ends, and is no longer due.
    [Fact]
    public async Task A_run_scheduled_for_retry_ends_and_is_no_longer_due()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false,
            options: ExecutionTestHost.Fast with { RecoveryBackoff = TimeSpan.FromSeconds(30) });
        var run = await MemberRunAsync(host, fixture, seeded.Profile);
        var instance = await ExecutionTestHost.RootAsync(fixture);
        var released = (await ExecutionTestHost.ClaimAsync(host, fixture, instance))!;
        Assert.True(await ExecutionTestHost.System(host, new ReleaseAgentInstance { Fence = released.Fence, Shutdown = false }));
        await using (var db = fixture.TenantDb())
        {
            Assert.Equal(AgentInstanceState.Runnable, (await db.AgentInstances.SingleAsync(Ct)).State);
            Assert.False(await ExecutionTestHost.DueNowAsync(host, instance));
        }
        await EveryRunAsync(host, fixture);

        Assert.Equal(CancelAgentRunOutcome.Cancelled, (await Cancel(host, run, fixture.Authority)).Outcome);
        await using (var db = fixture.TenantDb())
        {
            Assert.Equal(AgentRunOutcome.Cancelled, (await db.AgentRuns.SingleAsync(Ct)).Outcome);
            Assert.Equal(AgentInstanceState.Cancelled, (await db.AgentInstances.SingleAsync(Ct)).State);
            Assert.Equal(0, await ExecutionTestHost.DueAsync(host, db));
        }
        Assert.Null(await ExecutionTestHost.ClaimAsync(host, fixture, instance));
    }

    // Without AI management the operation is refused; with it but without the Every run scope, no run is found.
    [Fact]
    public async Task Members_are_refused_and_administrators_without_the_every_run_scope_find_no_run()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var run = await MemberRunAsync(host, fixture, seeded.Profile);

        var missing = await Assert.ThrowsAsync<OperationFailure>(() => Cancel(host, run, fixture.Authority));
        Assert.Equal((FailureCode.NotFound, "The run does not exist."), (missing.Code, missing.Message));
        await EveryRunAsync(host, fixture);
        Assert.Equal(FailureCode.NotFound, (await Assert.ThrowsAsync<OperationFailure>(() => Cancel(host, Guid.NewGuid(), fixture.Authority))).Code);
        Assert.Equal(FailureCode.PermissionDenied, (await Assert.ThrowsAsync<OperationFailure>(() => Cancel(host, run, Member(fixture)))).Code);

        await using var db = fixture.TenantDb();
        var unchanged = await db.AgentRuns.SingleAsync(Ct);
        Assert.Equal(((AgentRunOutcome?)null, (DateTimeOffset?)null), (unchanged.Outcome, unchanged.CancellationRequestedAt));
    }

    private static InvocationAuthority Member(IdentityFixture fixture) => fixture.Authority with { ActorId = fixture.OtherActor, ContinuityId = Guid.NewGuid() };

    private static async Task<Guid> MemberRunAsync(IHost host, IdentityFixture fixture, Guid profile) =>
        (await ExecutionTestHost.Invoke(host, new StartAgentRunRequest { ClientMessageId = Guid.NewGuid(), Text = "A member's question", ProfileId = profile },
            Member(fixture))).RunId!.Value;

    private static async Task EveryRunAsync(IHost host, IdentityFixture fixture)
    {
        var revision = (await ExecutionTestHost.Invoke(host, new GetAgentTraceLevelsRequest(), fixture.Authority)).Revision;
        await ExecutionTestHost.Invoke(host, new SetAgentTraceLevelsRequest
        {
            OwnRuns = AiTraceLevels.Structure | AiTraceLevels.Content | AiTraceLevels.Costs, EveryRun = AiTraceLevels.Structure, ExpectedRevision = revision
        }, fixture.Authority);
    }

    private static Task<CancelWorkspaceAgentRunResponse> Cancel(IHost host, Guid run, InvocationAuthority authority) =>
        ExecutionTestHost.Invoke(host, new CancelWorkspaceAgentRunRequest { RunId = run }, authority);
}
