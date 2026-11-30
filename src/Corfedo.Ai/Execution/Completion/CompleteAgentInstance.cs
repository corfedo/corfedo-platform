using Corfedo.Ai.Execution.Leases;
using Corfedo.Ai.Execution.Writing;
using Corfedo.Ai.Files;
using Corfedo.Ai.Runs;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Execution.Completion;

/// <summary>
/// Ends the instance and its lease without a further step: a failure, a reached spending limit or cost cap, or a completion whose answer is already
/// committed. For the root agent the run ends with <see cref="Outcome"/>; a subagent's parent receives its result or <c>subagent_failed</c>,
/// and a limit or cost cap ends the run.
/// </summary>
[Operation("ai.instances.complete", PlatformRole.AiExecutor)]
public sealed record CompleteAgentInstance : ITenantSystemOperation<AgentWriteResult>
{
    public Guid TenantId => Fence.TenantId;
    public required AgentFence Fence { get; init; }
    public required AgentRunOutcome Outcome { get; init; }
    public string? FailureCategory { get; init; }
}

public sealed class CompleteAgentInstanceHandler(CorfedoDbContext db, AgentExecutionOptions options, AgentRunWork work, TimeProvider time)
    : IOperationHandler<CompleteAgentInstance, AgentWriteResult>
{
    public async ValueTask<AgentWriteResult> Handle(CompleteAgentInstance request, CancellationToken cancellationToken)
    {
        var fence = request.Fence;
        var now = time.GetUtcNow();
        await using var transaction = await RunTransitions.BeginAsync(db, options.TransactionTimeout, cancellationToken);
        var run = await RunTransitions.LockRunAsync(db, fence.TenantId, fence.RunId, cancellationToken);
        if (run is null || run.Terminal || await work.GuardAsync(db, fence.TenantId, fence.Lease, cancellationToken) != AgentOwnership.Owned) return AgentWriteResult.Lost;
        if (!run.Open) return AgentWriteResult.RunStopped;
        var root = await db.AgentInstances.Where(x => x.AgentInstanceId == fence.AgentInstanceId).Select(x => x.ParentInvocationId == null)
            .SingleAsync(cancellationToken);
        if (request.Outcome is AgentRunOutcome.Failed or AgentRunOutcome.RecoveryExhausted or AgentRunOutcome.ContextExhausted
            or AgentRunOutcome.StructuredOutputInvalid or AgentRunOutcome.LimitReached or AgentRunOutcome.CostCapReached)
            await RunTransitions.FailAsync(db, work, fence.TenantId, fence.RunId, fence.AgentInstanceId, root, request.Outcome, request.FailureCategory, now,
                cancellationToken);
        else
        {
            await RunTransitions.EndInstanceAsync(db, fence.TenantId, fence.RunId, fence.AgentInstanceId, AgentInstanceState.Completed, null, now,
                cancellationToken);
            if (root) await RunTransitions.CompleteRunAsync(db, work, fence.TenantId, fence.RunId, request.Outcome, request.FailureCategory, now, cancellationToken);
            else await RunWaits.ResolveParentAsync(db, work, fence.TenantId, fence.RunId, fence.AgentInstanceId, AgentWaitOutcome.Result,
                RunWaits.SubagentAnswer("", request.Outcome, await ConversationFiles.WrittenByAsync(db, fence.TenantId, fence.AgentInstanceId, cancellationToken)),
                null, now, cancellationToken);
        }
        await work.EndAsync(db, fence.Lease, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return AgentWriteResult.Committed;
    }
}
