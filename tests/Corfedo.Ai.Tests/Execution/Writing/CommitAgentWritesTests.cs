using System.Data.Common;
using Corfedo.Ai.Execution.Admission;
using Corfedo.Ai.Execution.Completion;
using Corfedo.Ai.Execution.Leases;
using Corfedo.Ai.Execution.Writing;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Corfedo.Work;

namespace Corfedo.Ai.Tests.Execution.Writing;

[Trait("Category", "Integration")]
public sealed class CommitAgentWritesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // An expired lease fences its owner before any takeover. After a takeover the previous owner cannot append transcript, settle its
    // call, journal, renew, complete, stop or release, and neither can a fence of the new executor with the previous version.
    [Fact]
    public async Task A_takeover_fences_every_write_path_of_the_previous_owner()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var started = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile);
        var (run, instance) = (started.RunId!.Value, await ExecutionTestHost.RootAsync(fixture));
        var first = (await ExecutionTestHost.ClaimAsync(host, fixture, instance))!;
        var admitted = await ExecutionTestHost.System(host, new AdmitModelCall { Fence = first.Fence, StepNumber = 1, Model = first.Model, ProviderConnectionId = seeded.Connection, EstimatedInputTokens = 1000, MaximumOutputTokens = 1000 });
        Assert.Equal(ModelCallDecision.Normal, admitted.Decision);

        await ExecutionTestHost.ExpireLeaseAsync(host, instance);
        Assert.Equal(AgentWriteResult.Lost, await ExecutionTestHost.System(host,
            new CommitAgentWrites { Fence = first.Fence, Writes = [new AgentTextWrite { StepNumber = 1, Text = "expired" }] }));
        var second = (await ExecutionTestHost.ClaimAsync(host, fixture, instance))!;
        Assert.Equal((2L, 2), (second.Fence.ExecutionVersion, second.Fence.AttemptNumber));
        long sequence;
        await using (var db = fixture.TenantDb())
        {
            Assert.Equal(ModelCallState.Interrupted, (await db.ModelCalls.SingleAsync(Ct)).State);
            Assert.Equal(1, (await db.AgentInstances.SingleAsync(Ct)).ConsecutiveRecoveries);
            sequence = (await db.AgentRuns.SingleAsync(Ct)).LastEventSequence;
        }

        var stale = first.Fence;
        var invocation = Guid.NewGuid();
        AgentWrite[] writes =
        [
            new AgentTextWrite { StepNumber = 1, Text = "stale" },
            new AgentStepWrite
            {
                CallId = admitted.CallId, StepNumber = 1, Finish = AgentStepFinish.ToolCalls,
                Content = [new AgentToolCallWrite { ToolInvocationId = invocation, Name = "search_code", Arguments = "{}", Kind = ToolInvocationKind.Core }]
            },
            new AgentToolResultWrite { ToolInvocationId = invocation, Content = "{}", DurationMilliseconds = 1 }
        ];
        foreach (var write in writes)
            Assert.Equal(AgentWriteResult.Lost, await ExecutionTestHost.System(host, new CommitAgentWrites { Fence = stale, Writes = [write] }));
        Assert.Equal(ModelCallDecision.Lost, (await ExecutionTestHost.System(host, new AdmitModelCall
        {
            Fence = stale, StepNumber = 1, Model = first.Model, ProviderConnectionId = seeded.Connection, EstimatedInputTokens = 1000, MaximumOutputTokens = 1000
        })).Decision);
        var operations = host.Services.GetRequiredService<LeaseOperations>();
        Assert.False((await operations.RenewAsync(stale.Lease, Ct)).Valid);
        Assert.Equal(AgentWriteResult.Lost, await ExecutionTestHost.System(host, new CompleteAgentInstance
        {
            Fence = stale, Outcome = AgentRunOutcome.Completed
        }));
        Assert.False(await ExecutionTestHost.System(host, new StopAgentInstance { Fence = stale }));
        Assert.False(await ExecutionTestHost.System(host, new ReleaseAgentInstance { Fence = stale, Shutdown = false }));
        Assert.Equal(AgentWriteResult.Lost, await ExecutionTestHost.System(host,
            new CommitAgentWrites { Fence = second.Fence with { Lease = second.Fence.Lease with { Epoch = 1 } }, Writes = [writes[0]] }));

        await using (var db = fixture.TenantDb())
        {
            var current = await db.AgentRuns.SingleAsync(Ct);
            Assert.Equal((sequence, (AgentRunOutcome?)null, 1), (current.LastEventSequence, current.Outcome, current.ModelCallsAdmitted));
            Assert.Equal(2, await db.AgentTranscript.CountAsync(Ct));
            Assert.Empty(await db.ToolInvocations.ToListAsync(Ct));
            Assert.Equal(ModelCallState.Interrupted, (await db.ModelCalls.SingleAsync(Ct)).State);
            var owner = await db.AgentInstances.SingleAsync(Ct);
            var lease = await ExecutionTestHost.LeaseAsync(host, owner.AgentInstanceId);
            Assert.Equal((AgentInstanceState.Running, (OwnerId?)second.Fence.Lease.Owner, 2L), (owner.State, lease.Owner, lease.Epoch));
        }
        // The new owner writes normally.
        Assert.True((await operations.RenewAsync(second.Fence.Lease, Ct)).Valid);
        Assert.Equal(AgentWriteResult.Committed, await ExecutionTestHost.System(host,
            new CommitAgentWrites { Fence = second.Fence, Writes = [new AgentTextWrite { StepNumber = 1, Text = "current" }] }));
    }

    // A failed commit rolls back its sequence allocation with its events; the next commit continues the journal without a gap.
    [Fact]
    public async Task A_rolled_back_allocation_exposes_no_event_and_leaves_no_gap()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        var failure = new FailNextCommit();
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false, interceptor: failure);
        var started = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile);
        var claim = (await ExecutionTestHost.ClaimAsync(host, fixture, await ExecutionTestHost.RootAsync(fixture)))!;
        long before;
        await using (var db = fixture.TenantDb()) before = (await db.AgentRuns.SingleAsync(Ct)).LastEventSequence;

        failure.Armed = true;
        await Assert.ThrowsAnyAsync<Exception>(() => ExecutionTestHost.System(host,
            new CommitAgentWrites { Fence = claim.Fence, Writes = [new AgentTextWrite { StepNumber = 1, Text = "lost" }] }));
        await using (var db = fixture.TenantDb())
        {
            Assert.Equal(before, (await db.AgentRuns.SingleAsync(Ct)).LastEventSequence);
            Assert.Empty((await db.AgentStreamEvents.Select(x => x.Payload).ToListAsync(Ct)).OfType<TextDeltaEvent>());
        }

        Assert.Equal(AgentWriteResult.Committed, await ExecutionTestHost.System(host,
            new CommitAgentWrites { Fence = claim.Fence, Writes = [new AgentTextWrite { StepNumber = 1, Text = "kept" }] }));
        await using (var db = fixture.TenantDb())
        {
            var events = await db.AgentStreamEvents.OrderBy(x => x.Sequence).ToListAsync(Ct);
            Assert.Equal(Enumerable.Range(1, events.Count).Select(x => (long)x), events.Select(x => x.Sequence));
            Assert.Equal((before + 1, (AgentEventPayload)new TextDeltaEvent { StepNumber = 1, Text = "kept" }), (events[^1].Sequence, events[^1].Payload));
        }
    }

    // The writer drains results that are already queued into the transaction of their step. Text splits into events without dividing a
    // surrogate pair.
    [Fact]
    public async Task A_step_and_its_tool_results_commit_in_one_batch()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var started = await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile);
        var claim = (await ExecutionTestHost.ClaimAsync(host, fixture, await ExecutionTestHost.RootAsync(fixture)))!;
        var admitted = await ExecutionTestHost.System(host, new AdmitModelCall { Fence = claim.Fence, StepNumber = 1, Model = claim.Model, ProviderConnectionId = seeded.Connection, EstimatedInputTokens = 1000, MaximumOutputTokens = 1000 });
        var (search, read) = (Guid.NewGuid(), Guid.NewGuid());
        var text = new string('a', TextDeltaEvent.MaximumLength - 1) + "\U0001F600tail";

        Assert.Equal(AgentWriteResult.Committed, await ExecutionTestHost.System(host, new CommitAgentWrites
        {
            Fence = claim.Fence,
            Writes =
            [
                new AgentTextWrite { StepNumber = 1, Text = text },
                new AgentStepWrite
                {
                    CallId = admitted.CallId, StepNumber = 1, Finish = AgentStepFinish.ToolCalls,
                    Content =
                    [
                        new AgentToolCallWrite { ToolInvocationId = search, Name = "search_code", Arguments = "{}", Kind = ToolInvocationKind.Core },
                        new AgentToolCallWrite { ToolInvocationId = read, Name = "read_file", Arguments = "{}", Kind = ToolInvocationKind.Core }
                    ]
                },
                new AgentToolResultWrite { ToolInvocationId = read, Content = "read", DurationMilliseconds = 1 },
                new AgentToolResultWrite { ToolInvocationId = search, Content = "search", ErrorCode = "unavailable", DurationMilliseconds = 1 }
            ]
        }));

        await using var db = fixture.TenantDb();
        Assert.Equal([(search, ToolInvocationState.Failed), (read, ToolInvocationState.Completed)],
            (await db.ToolInvocations.OrderBy(x => x.Ordinal).ToListAsync(Ct)).Select(x => (x.ToolInvocationId, x.State)));
        Assert.Equal([read, search], (await db.AgentTranscript.OrderBy(x => x.Ordinal).ToListAsync(Ct)).OfType<TranscriptToolResult>().Select(x => x.ToolInvocationId));
        Assert.Equal(ModelCallState.Settled, (await db.ModelCalls.SingleAsync(Ct)).State);
        var deltas = (await db.AgentStreamEvents.OrderBy(x => x.Sequence).Select(x => x.Payload).ToListAsync(Ct)).OfType<TextDeltaEvent>().ToArray();
        Assert.Equal([TextDeltaEvent.MaximumLength - 1, 6], deltas.Select(x => x.Text.Length));
        Assert.Equal(text, string.Concat(deltas.Select(x => x.Text)));
    }

    // The root agent's last step ends the instance and the run in its own transaction, so a crash after it cannot repeat the call.
    [Fact]
    public async Task The_last_step_ends_the_instance_and_its_run_with_it()
    {
        await using var fixture = await AccessTestData.AdministratorAsync();
        var seeded = await AiTestData.SeedAsync(fixture);
        using var host = await ExecutionTestHost.StartAsync(fixture, new ScriptedModel(), consume: false);
        var run = (await ExecutionTestHost.StartRunAsync(host, fixture, seeded.Profile)).RunId!.Value;
        var claim = (await ExecutionTestHost.ClaimAsync(host, fixture, await ExecutionTestHost.RootAsync(fixture)))!;
        var admitted = await ExecutionTestHost.System(host, new AdmitModelCall { Fence = claim.Fence, StepNumber = 1, Model = claim.Model, ProviderConnectionId = seeded.Connection, EstimatedInputTokens = 1000, MaximumOutputTokens = 1000 });

        Assert.Equal(AgentWriteResult.Committed, await ExecutionTestHost.System(host, new CommitAgentWrites
        {
            Fence = claim.Fence,
            Writes = [new AgentStepWrite { CallId = admitted.CallId, StepNumber = 1, Content = [new AgentStepText { Text = "Answer." }], Finish = AgentStepFinish.Stop, Outcome = AgentRunOutcome.Completed }]
        }));

        await using (var db = fixture.TenantDb())
        {
            var ended = await db.AgentRuns.SingleAsync(Ct);
            Assert.Equal((AgentRunOutcome.Completed, 0), (ended.Outcome, ended.FinalCallsReserved));
            Assert.Equal(AgentInstanceState.Completed, (await db.AgentInstances.SingleAsync(Ct)).State);
            Assert.Equal(AgentAttemptOutcome.Completed, (await db.AgentInstanceAttempts.SingleAsync(Ct)).Outcome);
            var payloads = await db.AgentStreamEvents.OrderBy(x => x.Sequence).Select(x => x.Payload).ToListAsync(Ct);
            Assert.IsType<StepCompletedEvent>(payloads[^2]);
            Assert.Equivalent(new RunCompletedEvent { Outcome = AgentRunOutcome.Completed }, payloads[^1], strict: true);
        }
        Assert.Null(await ExecutionTestHost.ClaimAsync(host, fixture, claim.Fence.AgentInstanceId));
    }

    private sealed class FailNextCommit : DbTransactionInterceptor
    {
        public volatile bool Armed;

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData data, InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            if (Armed && data.Context?.ChangeTracker.Entries<AgentStreamEvent>().Any() == true)
            {
                Armed = false;
                throw new InvalidOperationException("Injected commit failure.");
            }
            return ValueTask.FromResult(result);
        }
    }
}
