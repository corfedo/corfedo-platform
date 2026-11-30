using Corfedo.Ai.Execution.Leases;
using Corfedo.Ai.Runs;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Execution.Completion;

/// <summary>
/// The executor observed that its run stopped or its instance ended: the instance ends as cancelled when cancellation was requested, and the
/// run completes as cancelled once no instance runs; a passed deadline ends the run as deadline-limited. The lease ends with it, also when a
/// run transition already ended the instance. Returns false when the lease is lost, which leaves nothing to do, or the instance still runs
/// in an open run, which the caller releases.
/// </summary>
[Operation("ai.instances.stop", PlatformRole.AiExecutor)]
public sealed record StopAgentInstance : ITenantSystemOperation<bool>
{
    public Guid TenantId => Fence.TenantId;
    public required AgentFence Fence { get; init; }
}

public sealed class StopAgentInstanceHandler(CorfedoDbContext db, AgentExecutionOptions options, AgentRunWork work, TimeProvider time)
    : IOperationHandler<StopAgentInstance, bool>
{
    public async ValueTask<bool> Handle(StopAgentInstance request, CancellationToken cancellationToken)
    {
        var fence = request.Fence;
        var now = time.GetUtcNow();
        await using var transaction = await RunTransitions.BeginAsync(db, options.TransactionTimeout, cancellationToken);
        var run = await RunTransitions.LockRunAsync(db, fence.TenantId, fence.RunId, cancellationToken);
        var ownership = await work.GuardAsync(db, fence.TenantId, fence.Lease, cancellationToken);
        if (ownership == AgentOwnership.Lost) return false;
        // An instance a run transition already ended, or a terminal run, leaves only the lease to end.
        if (ownership == AgentOwnership.Owned && run is { Terminal: false })
        {
            if (run.CancellationRequested)
            {
                await RunTransitions.EndInstanceAsync(db, fence.TenantId, fence.RunId, fence.AgentInstanceId, AgentInstanceState.Cancelled, null, now,
                    cancellationToken);
                if ((await RunTransitions.RunningAsync(db, fence.TenantId, fence.RunId, cancellationToken)).Length == 0)
                    await RunTransitions.CompleteRunAsync(db, work, fence.TenantId, fence.RunId, AgentRunOutcome.Cancelled, null, now, cancellationToken);
            }
            else if (run.DeadlinePassed)
                await RunTransitions.ExpireAsync(db, work, fence.TenantId, fence.RunId, cancellationRequested: false, now, cancellationToken,
                    fence.AgentInstanceId);
            else return false;
        }
        await work.EndAsync(db, fence.Lease, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
