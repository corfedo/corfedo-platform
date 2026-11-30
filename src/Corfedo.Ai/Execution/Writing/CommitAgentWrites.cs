using Corfedo.Ai.Conversations;
using Corfedo.Ai.Execution.Leases;
using Corfedo.Ai.Files;
using Corfedo.Ai.Runs.Tools;
using Corfedo.Ai.Runs;
using Corfedo.Ai.Spending;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Execution.Writing;

/// <summary>
/// Commits a batch of the ordered writer in one fenced transaction. A step opens the waits of its delegate and client tool calls or answers
/// them at once; the instance's last step ends it and its lease, and the run for the root agent or the parent's wait for a subagent.
/// </summary>
[Operation("ai.instances.write", PlatformRole.AiExecutor)]
public sealed record CommitAgentWrites : ITenantSystemOperation<AgentWriteResult>
{
    public Guid TenantId => Fence.TenantId;
    public required AgentFence Fence { get; init; }
    public required IReadOnlyList<AgentWrite> Writes { get; init; }
    public override string ToString() => $"CommitAgentWrites {{ Fence = {Fence}, Writes = {Writes.Count} }}";
}

public sealed class CommitAgentWritesHandler(CorfedoDbContext db, AgentExecutionOptions options, AgentRunWork work, TimeProvider time)
    : IOperationHandler<CommitAgentWrites, AgentWriteResult>
{
    public async ValueTask<AgentWriteResult> Handle(CommitAgentWrites request, CancellationToken cancellationToken)
    {
        var fence = request.Fence;
        var now = time.GetUtcNow();
        await using var transaction = await RunTransitions.BeginAsync(db, options.TransactionTimeout, cancellationToken);
        var run = await RunTransitions.LockRunAsync(db, fence.TenantId, fence.RunId, cancellationToken);
        // A committed step is progress: Work's takeover count restarts as the recovery count does.
        if (run is null || run.Terminal
            || await work.GuardAsync(db, fence.TenantId, fence.Lease, cancellationToken, progressed: request.Writes.Any(x => x is AgentStepWrite)) != AgentOwnership.Owned)
            return AgentWriteResult.Lost;
        if (!run.Open) return AgentWriteResult.RunStopped;

        var ordinal = await db.AgentTranscript.Where(x => x.AgentInstanceId == fence.AgentInstanceId).MaxAsync(x => (int?)x.Ordinal, cancellationToken) ?? 0;
        List<AgentEventPayload> events = [];
        AgentRunOutcome? ending = null;
        var answer = "";
        foreach (var write in request.Writes)
        {
            if (ending is not null) throw new InvalidOperationException("The instance's last step is its last write.");
            switch (write)
            {
                case AgentTextWrite text:
                    for (var offset = 0; offset < text.Text.Length;)
                    {
                        var length = Math.Min(TextDeltaEvent.MaximumLength, text.Text.Length - offset);
                        // A surrogate pair stays within one event.
                        if (offset + length < text.Text.Length && char.IsHighSurrogate(text.Text[offset + length - 1])) length--;
                        events.Add(new TextDeltaEvent { StepNumber = text.StepNumber, Text = text.Text.Substring(offset, length) });
                        offset += length;
                    }
                    break;
                case AgentStepWrite step:
                    if (step.Outcome is not null && step.ToolCalls.Count > 0) throw new InvalidOperationException("A last step has no tool calls.");
                    ordinal = await StepAsync(fence, step, ordinal, now, cancellationToken);
                    ending = step.Outcome;
                    answer = string.Concat(step.Content.OfType<AgentStepText>().Select(x => x.Text));
                    events.Add(new StepCompletedEvent
                    {
                        AgentInstanceId = fence.AgentInstanceId, StepNumber = step.StepNumber, Finish = step.Finish, ToolCallCount = step.ToolCalls.Count
                    });
                    events.AddRange(step.ToolCalls.Select(x => new ToolStartedEvent
                    {
                        AgentInstanceId = fence.AgentInstanceId, ToolInvocationId = x.ToolInvocationId, Name = x.Name, Arguments = RunToolCalls.Shorten(x.Arguments),
                        Client = x.Kind == ToolInvocationKind.Client
                    }));
                    foreach (var answered in await StepWaits.OpenAsync(db, work, options, fence, step, events, now, cancellationToken))
                        ordinal = await ResultAsync(fence, run.ConversationId, answered, ordinal, events, now, cancellationToken);
                    break;
                case AgentToolResultWrite result:
                    ordinal = await ResultAsync(fence, run.ConversationId, result, ordinal, events, now, cancellationToken);
                    break;
                case AgentSegmentWrite segment:
                    db.AgentTranscript.Add(new TranscriptSegmentStarted
                    {
                        TenantId = fence.TenantId, RunId = fence.RunId, AgentInstanceId = fence.AgentInstanceId, Ordinal = ++ordinal, StepNumber = segment.StepNumber,
                        CreatedAt = now
                    });
                    db.AgentTranscript.Add(new TranscriptUserInput
                    {
                        TenantId = fence.TenantId, RunId = fence.RunId, AgentInstanceId = fence.AgentInstanceId, Ordinal = ++ordinal, StepNumber = segment.StepNumber,
                        Text = segment.Text, CreatedAt = now
                    });
                    break;
                default: throw new InvalidOperationException($"Unknown agent write {write.GetType().Name}.");
            }
        }
        await RunTransitions.AppendAsync(db, work, fence.TenantId, fence.RunId, fence.ExecutionVersion, events, now, cancellationToken);
        // A repaired answer that still does not conform to the output schema fails the run; only the root agent's answer is validated.
        if (ending is AgentRunOutcome.StructuredOutputInvalid)
            await RunTransitions.FailAsync(db, work, fence.TenantId, fence.RunId, fence.AgentInstanceId, root: true, AgentRunOutcome.StructuredOutputInvalid,
                RunTransitions.StructuredOutputInvalid, now, cancellationToken);
        else if (ending is { } outcome)
        {
            await RunTransitions.EndInstanceAsync(db, fence.TenantId, fence.RunId, fence.AgentInstanceId, AgentInstanceState.Completed, null, now, cancellationToken);
            if (await db.AgentInstances.Where(x => x.AgentInstanceId == fence.AgentInstanceId).Select(x => x.ParentInvocationId == null).SingleAsync(cancellationToken))
            {
                var unresolved = await AnswerCitations.ResolveAsync(db, fence.TenantId, run.ConversationId, fence.RunId, answer, cancellationToken);
                await RunTransitions.CompleteRunAsync(db, work, fence.TenantId, fence.RunId, outcome, null, now, cancellationToken, unresolved);
            }
            // A subagent's answer is its parent's tool result; citations resolve only against the root's answer.
            else await RunWaits.ResolveParentAsync(db, work, fence.TenantId, fence.RunId, fence.AgentInstanceId, AgentWaitOutcome.Result,
                RunWaits.SubagentAnswer(answer, outcome, await ConversationFiles.WrittenByAsync(db, fence.TenantId, fence.AgentInstanceId, cancellationToken)),
                null, now, cancellationToken);
        }
        if (ending is not null) await work.EndAsync(db, fence.Lease, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return AgentWriteResult.Committed;
    }

    // The step's transcript entries in response order and its tool invocations, the settlement of its call, and a reset of the consecutive
    // recoveries: the instance committed a new step of its own.
    private async Task<int> StepAsync(AgentFence fence, AgentStepWrite step, int ordinal, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (tenant, run, instance) = (fence.TenantId, fence.RunId, fence.AgentInstanceId);
        var parent = await db.AgentInstances.Where(x => x.AgentInstanceId == instance).Select(x => x.ParentInvocationId).SingleAsync(cancellationToken);
        var calls = 0;
        foreach (var content in step.Content)
        {
            AgentTranscriptEntry entry = content switch
            {
                AgentStepText text => new TranscriptAssistantText { Text = text.Text },
                AgentStepReasoning reasoning => new TranscriptReasoning
                {
                    Provider = reasoning.Provider, Endpoint = reasoning.Endpoint, Model = reasoning.Model, Continuation = reasoning.Continuation
                },
                AgentToolCallWrite call => new TranscriptToolCall { ToolInvocationId = call.ToolInvocationId, ToolName = call.Name, Arguments = call.Arguments },
                _ => throw new InvalidOperationException($"Unknown step content {content.GetType().Name}.")
            };
            if (content is AgentToolCallWrite invocation)
                db.ToolInvocations.Add(new()
                {
                    ToolInvocationId = invocation.ToolInvocationId, TenantId = tenant, RunId = run, AgentInstanceId = instance, ParentInvocationId = parent,
                    StepNumber = step.StepNumber, Ordinal = calls++, Name = invocation.Name, Kind = invocation.Kind, State = ToolInvocationState.Started,
                    StartedAt = now
                });
            (entry.TenantId, entry.RunId, entry.AgentInstanceId, entry.Ordinal, entry.StepNumber, entry.CreatedAt) =
                (tenant, run, instance, ++ordinal, step.StepNumber, now);
            db.AgentTranscript.Add(entry);
        }
        await SettleAsync(fence, step, now, cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ai.agent_instances SET "ConsecutiveRecoveries" = 0 WHERE "TenantId" = {tenant} AND "AgentInstanceId" = {instance}
            """, cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ai.attempts SET "ToolCallCount" = "ToolCallCount" + {calls}
            WHERE "TenantId" = {tenant} AND "AgentInstanceId" = {instance} AND "AttemptNumber" = {fence.AttemptNumber}
            """, cancellationToken);
        // Results of these calls may follow in the same batch and look their invocations up.
        await db.SaveChangesAsync(cancellationToken);
        return ordinal;
    }

    // Settles the step's admitted call once: a reported cost, otherwise the cost priced from its usage, otherwise unknown and charged at the
    // estimate. The estimate leaves the run's reserved cost and the charge advances its committed cost and the monthly spend counters.
    private async Task SettleAsync(AgentFence fence, AgentStepWrite step, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (tenant, run, instance) = (fence.TenantId, fence.RunId, fence.AgentInstanceId);
        var usage = step.Usage;
        var target = await db.ModelCalls.AsNoTracking().Where(x => x.CallId == step.CallId).Select(x => new { x.ProviderConnectionId, x.Model })
            .SingleAsync(cancellationToken);
        var priced = step.ReportedCost is null
            ? CallPricing.Cost(await CallPricing.TiersAsync(db, target.ProviderConnectionId, target.Model, cancellationToken), usage.InputTokens,
                usage.OutputTokens, usage.CacheReadTokens, usage.CacheWriteTokens, usage.ReasoningTokens)
            : null;
        var cost = step.ReportedCost ?? priced;
        int? source = step.ReportedCost is not null ? (int)CostSource.Reported : priced is not null ? (int)CostSource.Priced : null;
        var charged = await db.Database.SqlQuery<decimal>($"""
            WITH settled AS (
                UPDATE ai.model_calls SET "State" = {(int)ModelCallState.Settled}, "SettledAt" = {now}, "InputTokens" = {usage.InputTokens},
                    "OutputTokens" = {usage.OutputTokens}, "CacheReadTokens" = {usage.CacheReadTokens}, "CacheWriteTokens" = {usage.CacheWriteTokens},
                    "ReasoningTokens" = {usage.ReasoningTokens}, "Cost" = {cost}, "CostSource" = {source}
                WHERE "TenantId" = {tenant} AND "CallId" = {step.CallId} AND "AgentInstanceId" = {instance} AND "State" = {(int)ModelCallState.Admitted}
                RETURNING "CostEstimate", coalesce("Cost", "CostEstimate") AS charge)
            UPDATE ai.runs SET "CostReserved" = "CostReserved" - s."CostEstimate", "CostCommitted" = "CostCommitted" + s.charge
            FROM settled s WHERE "TenantId" = {tenant} AND "Id" = {run}
            RETURNING s.charge AS "Value"
            """).ToListAsync(cancellationToken);
        if (charged.Count != 1) throw new InvalidOperationException("A step settles exactly its own admitted call.");
        await RunTransitions.ChargeAsync(db, tenant, run, charged[0], now, cancellationToken);
    }

    private async Task<int> ResultAsync(AgentFence fence, Guid conversation, AgentToolResultWrite result, int ordinal, List<AgentEventPayload> events, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var call = await db.ToolInvocations.Where(x => x.ToolInvocationId == result.ToolInvocationId && x.AgentInstanceId == fence.AgentInstanceId)
            .Select(x => new { x.StepNumber, x.Kind }).SingleOrDefaultAsync(cancellationToken)
            ?? throw new InvalidOperationException("A tool result belongs to a committed call of its instance.");
        var step = call.StepNumber;
        events.Add(new ToolCompletedEvent
        {
            AgentInstanceId = fence.AgentInstanceId, ToolInvocationId = result.ToolInvocationId, ResultCount = result.ResultCount, ErrorCode = result.ErrorCode,
            DurationMilliseconds = result.DurationMilliseconds, Client = call.Kind == ToolInvocationKind.Client, Evidence = [.. result.Evidence.Select(x => new ToolEvidenceEntry
            {
                Key = x.CitationKey, Kind = x.Identity.Kind, RepositoryId = x.Identity.RepositoryId, RepositoryName = x.RepositoryName,
                Revision = x.Identity.Revision, Path = x.Identity.Path, AdvisoryId = x.Identity.Advisory, FindingId = x.Identity.FindingId, Lines = x.Lines
            })]
        });
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ai.tool_invocations SET "State" = {(int)(result.ErrorCode is null ? ToolInvocationState.Completed : ToolInvocationState.Failed)},
                "ErrorCode" = {result.ErrorCode}, "ResultCount" = {result.ResultCount}, "CompletedAt" = {now}
            WHERE "TenantId" = {fence.TenantId} AND "ToolInvocationId" = {result.ToolInvocationId} AND "State" = {(int)ToolInvocationState.Started}
            """, cancellationToken);
        db.AgentTranscript.Add(new TranscriptToolResult
        {
            TenantId = fence.TenantId, RunId = fence.RunId, AgentInstanceId = fence.AgentInstanceId, Ordinal = ++ordinal, StepNumber = step,
            ToolInvocationId = result.ToolInvocationId, Content = result.Content, IsError = result.ErrorCode is not null, CreatedAt = now
        });
        db.EvidenceOccurrences.AddRange(result.Evidence.Select(x => new EvidenceOccurrence
        {
            TenantId = fence.TenantId, ConversationId = conversation, RunId = fence.RunId, ToolInvocationId = result.ToolInvocationId, Ordinal = x.Ordinal,
            Rank = x.Rank, Lines = [.. x.Lines.Select(y => new EvidenceLines { Start = y.Start, End = y.End })]
        }));
        return ordinal;
    }
}
