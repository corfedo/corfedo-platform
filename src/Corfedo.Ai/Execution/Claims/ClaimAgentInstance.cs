using Corfedo.Ai.Execution.Leases;
using Corfedo.Ai.Runs;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Execution.Claims;

/// <summary>
/// The first guarded transaction of a claimed agent instance: it locks the run, guards the lease and starts a new attempt of a runnable
/// instance in an open run. An instance still running was interrupted and is recovered first, as a counted recovery; a run past its deadline
/// expires. Returns null, with the lease ended, when the instance is not to run: awaiting or terminal, its run not open, or the recovery
/// cancelled or failed it.
/// </summary>
[Operation("ai.instances.claim", PlatformRole.AiExecutor)]
public sealed record ClaimAgentInstance : ITenantSystemOperation<AgentClaim?>
{
    public required Guid TenantId { get; init; }
    public required Lease<Guid> Lease { get; init; }
    public override string ToString() => $"ClaimAgentInstance {{ TenantId = {TenantId}, AgentInstanceId = {Lease.Key}, Epoch = {Lease.Epoch} }}";
}

/// <summary>Everything the loop of a claimed instance needs, loaded after the claim committed.</summary>
public sealed record AgentClaim
{
    public required AgentFence Fence { get; init; }
    public required bool Root { get; init; }
    public required Guid ProviderConnectionId { get; init; }
    public required string Model { get; init; }
    public required string SystemPrompt { get; init; }
    // The schema the root agent's answer conforms to; subagents answer their parent freely.
    public string? OutputSchema { get; init; }
    public required IReadOnlyList<AiToolDefinition> Tools { get; init; }
    public required IReadOnlyList<AgentTranscriptEntry> Transcript { get; init; }
    public required int ToolCallsPerResponse { get; init; }
    public required int OutputTokensPerCall { get; init; }
    public required int ContextThresholdPercent { get; init; }
    public required DateTimeOffset Deadline { get; init; }
    // The run's stored authority, which every tool call asserts and Gateway derives again from the run.
    public required StoredRunAuthority Authority { get; init; }
    public override string ToString() => $"AgentClaim {{ Fence = {Fence} }}";
}

public sealed class ClaimAgentInstanceHandler(CorfedoDbContext db, AgentExecutionOptions options, AgentRunWork work, TimeProvider time)
    : IOperationHandler<ClaimAgentInstance, AgentClaim?>
{
    private sealed class LockedInstance
    {
        public AgentInstanceState State { get; set; }
        public bool Root { get; set; }
    }

    public async ValueTask<AgentClaim?> Handle(ClaimAgentInstance request, CancellationToken cancellationToken)
    {
        var tenant = request.TenantId;
        var instanceId = request.Lease.Key;
        var now = time.GetUtcNow();
        var runId = await db.AgentInstances.AsNoTracking().Where(x => x.AgentInstanceId == instanceId).Select(x => (Guid?)x.RunId)
            .SingleOrDefaultAsync(cancellationToken);
        if (runId is not { } runKey) return null;
        var fence = new AgentFence { TenantId = tenant, RunId = runKey, Lease = request.Lease, AttemptNumber = 0 };
        bool root;
        await using (var transaction = await RunTransitions.BeginAsync(db, options.TransactionTimeout, cancellationToken))
        {
            var run = await RunTransitions.LockRunAsync(db, tenant, runKey, cancellationToken);
            if (await work.GuardAsync(db, fence.TenantId, fence.Lease, cancellationToken) == AgentOwnership.Lost) return null;
            var instance = (await db.Database.SqlQuery<LockedInstance>($"""
                SELECT "State", "ParentInvocationId" IS NULL AS "Root" FROM ai.agent_instances WHERE "TenantId" = {tenant} AND "AgentInstanceId" = {instanceId}
                """).ToListAsync(cancellationToken)).Single();
            root = instance.Root;
            var runnable = run is { Terminal: false } && instance.State is AgentInstanceState.Runnable or AgentInstanceState.Running;
            if (runnable && run!.DeadlinePassed)
            {
                await RunTransitions.ExpireAsync(db, work, tenant, runKey, run.CancellationRequested, now, cancellationToken, instanceId);
                runnable = false;
            }
            // An instance still running lost its previous holder, or its hold ended without a transition: that attempt is settled first.
            else if (runnable && instance.State == AgentInstanceState.Running)
                runnable = await RunTransitions.RecoverAsync(db, work, tenant, runKey, instanceId, root, run!.CancellationRequested, counted: true,
                    options.MaximumConsecutiveRecoveries, now, cancellationToken) is not null;
            runnable &= run is { Open: true };
            if (!runnable)
            {
                await work.EndAsync(db, fence.Lease, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return null;
            }

            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE ai.agent_instances SET "State" = {(int)AgentInstanceState.Running} WHERE "TenantId" = {tenant} AND "AgentInstanceId" = {instanceId}
                """, cancellationToken);
            var attempt = await db.AgentInstanceAttempts.Where(x => x.AgentInstanceId == instanceId)
                .MaxAsync(x => (int?)x.AttemptNumber, cancellationToken) + 1 ?? 1;
            db.AgentInstanceAttempts.Add(new()
            {
                TenantId = tenant, RunId = runKey, AgentInstanceId = instanceId, AttemptNumber = attempt, ExecutionVersion = fence.ExecutionVersion,
                ExecutorId = request.Lease.Owner.Value, StartedAt = now
            });
            List<AgentEventPayload> events = [];
            // The root's first claim moves the run from queued to running.
            if (root && attempt == 1) events.Add(new RunStateChangedEvent { Status = AgentRunStatus.Running });
            events.Add(new AttemptStartedEvent
            {
                AgentInstanceId = instanceId, AttemptNumber = attempt,
                DiscardedStepNumber = root && attempt > 1 ? await UncommittedTextStepAsync(tenant, runKey, instanceId, cancellationToken) : null
            });
            await RunTransitions.AppendAsync(db, work, tenant, runKey, fence.ExecutionVersion, events, now, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            fence = fence with { AttemptNumber = attempt };
        }
        return await LoadAsync(fence, root, cancellationToken);
    }

    // The first root step after its last committed one with text streamed since the root's latest attempt started.
    private async Task<int?> UncommittedTextStepAsync(Guid tenant, Guid run, Guid root, CancellationToken cancellationToken)
    {
        var committed = await db.AgentTranscript.AsNoTracking().Where(x => x.AgentInstanceId == root).MaxAsync(x => (int?)x.StepNumber, cancellationToken) ?? 0;
        return (await db.Database.SqlQuery<int?>($"""
            SELECT min(("Payload"::jsonb ->> 'stepNumber')::int) AS "Value" FROM ai.events
            WHERE "TenantId" = {tenant} AND "RunId" = {run} AND "Kind" = {(short)AgentEventKind.TextDelta}
                AND ("Payload"::jsonb ->> 'stepNumber')::int > {committed}
                AND "Sequence" > coalesce((SELECT max("Sequence") FROM ai.events
                    WHERE "TenantId" = {tenant} AND "RunId" = {run} AND "Kind" = {(short)AgentEventKind.AttemptStarted}
                        AND "Payload"::jsonb ->> 'agentInstanceId' = {root.ToString()}), 0)
            """).ToListAsync(cancellationToken)).Single();
    }

    private async Task<AgentClaim> LoadAsync(AgentFence fence, bool root, CancellationToken cancellationToken)
    {
        var run = await db.AgentRuns.AsNoTracking().Where(x => x.Id == fence.RunId)
            .Select(x => new { x.ProviderConnectionId, x.ToolCallsPerResponse, x.OutputTokensPerCall, x.ContextThresholdPercent, x.Deadline }).SingleAsync(cancellationToken);
        var instance = await db.AgentInstances.AsNoTracking().Where(x => x.AgentInstanceId == fence.AgentInstanceId).Select(x => new { x.Model, x.Composition })
            .SingleAsync(cancellationToken);
        var outputSchema = await db.AgentRunCompositions.AsNoTracking().Where(x => x.RunId == fence.RunId).Select(x => x.OutputSchema).SingleAsync(cancellationToken);
        // The instance runs with the system prompt and tool list of its composition.
        var systemPrompt = await (from prompt in db.AgentRunPrompts.AsNoTracking()
                                  join definition in db.AiPromptDefinitions.AsNoTracking()
                                      on new { prompt.TenantId, Hash = prompt.PromptHash } equals new { definition.TenantId, definition.Hash }
                                  where prompt.RunId == fence.RunId && prompt.Composition == instance.Composition select definition.Text)
            .SingleOrDefaultAsync(cancellationToken) ?? throw new InvalidOperationException($"The run has no {instance.Composition} composition.");
        var tools = await (from tool in db.AgentRunTools.AsNoTracking()
                           join definition in db.AiToolDefinitions.AsNoTracking() on tool.ToolDefinitionHash equals definition.Hash
                           where tool.RunId == fence.RunId && tool.Composition == instance.Composition orderby tool.Ordinal select definition)
            .ToListAsync(cancellationToken);
        var transcript = await db.AgentTranscript.AsNoTracking().Where(x => x.AgentInstanceId == fence.AgentInstanceId).OrderBy(x => x.Ordinal)
            .ToListAsync(cancellationToken);
        var authority = await StoredRunAuthority.Of(db.AgentRuns.AsNoTracking().Where(x => x.Id == fence.RunId)).SingleAsync(cancellationToken);
        return new()
        {
            Fence = fence, Root = root, ProviderConnectionId = run.ProviderConnectionId, Model = instance.Model, SystemPrompt = systemPrompt,
            OutputSchema = root ? outputSchema : null, Tools = tools,
            Transcript = transcript, ToolCallsPerResponse = run.ToolCallsPerResponse, OutputTokensPerCall = run.OutputTokensPerCall,
            ContextThresholdPercent = run.ContextThresholdPercent, Deadline = run.Deadline,
            Authority = authority
        };
    }
}
