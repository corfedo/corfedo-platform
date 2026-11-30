using Corfedo.Ai.Execution.Leases;
using Corfedo.Ai.Runs;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Execution.Waits;

public enum AgentAwaitResult { Awaiting = 0, Dispatched = 1, Lost = 2, RunStopped = 3 }

/// <summary>
/// Ends the executor's attempt and lease of an instance whose turn has wait calls, once its synchronous results are committed. With an open
/// wait the instance awaits, not due, and the resolution of its last open wait makes it due; when every wait already resolved, it is due
/// now. Either way the next attempt continues from the committed transcript.
/// </summary>
[Operation("ai.instances.await", PlatformRole.AiExecutor)]
public sealed record AwaitAgentInstance : ITenantSystemOperation<AgentAwaitResult>
{
    public Guid TenantId => Fence.TenantId;
    public required AgentFence Fence { get; init; }
}

public sealed class AwaitAgentInstanceHandler(CorfedoDbContext db, AgentExecutionOptions options, AgentRunWork work, TimeProvider time)
    : IOperationHandler<AwaitAgentInstance, AgentAwaitResult>
{
    public async ValueTask<AgentAwaitResult> Handle(AwaitAgentInstance request, CancellationToken cancellationToken)
    {
        var fence = request.Fence;
        await using var transaction = await RunTransitions.BeginAsync(db, options.TransactionTimeout, cancellationToken);
        var run = await RunTransitions.LockRunAsync(db, fence.TenantId, fence.RunId, cancellationToken);
        if (run is null || run.Terminal || await work.GuardAsync(db, fence.TenantId, fence.Lease, cancellationToken) != AgentOwnership.Owned) return AgentAwaitResult.Lost;
        if (!run.Open) return AgentAwaitResult.RunStopped;
        await RunTransitions.EndAttemptAsync(db, fence.TenantId, fence.AgentInstanceId, AgentAttemptOutcome.Awaiting, null, time.GetUtcNow(), cancellationToken);
        await work.EndAsync(db, fence.Lease, cancellationToken);
        AgentAwaitResult result;
        if (await RunWaits.AnyOpenAsync(db, fence.TenantId, fence.AgentInstanceId, cancellationToken))
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE ai.agent_instances SET "State" = {(int)AgentInstanceState.Awaiting}
                WHERE "TenantId" = {fence.TenantId} AND "AgentInstanceId" = {fence.AgentInstanceId}
                """, cancellationToken);
            result = AgentAwaitResult.Awaiting;
        }
        else
        {
            await RunWaits.DispatchAsync(db, work, fence.TenantId, fence.AgentInstanceId, cancellationToken);
            result = AgentAwaitResult.Dispatched;
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }
}
