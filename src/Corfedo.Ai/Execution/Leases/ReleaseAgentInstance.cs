using Corfedo.Ai.Runs;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Execution.Leases;

/// <summary>
/// Gives up an owned instance after a transient failure or on executor shutdown: it is recovered, its lease ends, and it is due again, at
/// once after a shutdown and after the recovery backoff otherwise. Only a release after a failure counts as a consecutive recovery.
/// </summary>
[Operation("ai.instances.release", PlatformRole.AiExecutor)]
public sealed record ReleaseAgentInstance : ITenantSystemOperation<bool>
{
    public Guid TenantId => Fence.TenantId;
    public required AgentFence Fence { get; init; }
    public required bool Shutdown { get; init; }
}

public sealed class ReleaseAgentInstanceHandler(CorfedoDbContext db, AgentExecutionOptions options, AgentRunWork work, TimeProvider time)
    : IOperationHandler<ReleaseAgentInstance, bool>
{
    public async ValueTask<bool> Handle(ReleaseAgentInstance request, CancellationToken cancellationToken)
    {
        var fence = request.Fence;
        await using var transaction = await RunTransitions.BeginAsync(db, options.TransactionTimeout, cancellationToken);
        var run = await RunTransitions.LockRunAsync(db, fence.TenantId, fence.RunId, cancellationToken);
        var ownership = await work.GuardAsync(db, fence.TenantId, fence.Lease, cancellationToken);
        if (ownership == AgentOwnership.Lost) return false;
        // An instance a run transition already ended only gives up its lease.
        if (ownership == AgentOwnership.Ended || run is null || run.Terminal)
        {
            await work.EndAsync(db, fence.Lease, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        var root = await db.AgentInstances.Where(x => x.AgentInstanceId == fence.AgentInstanceId).Select(x => x.ParentInvocationId == null)
            .SingleAsync(cancellationToken);
        var now = time.GetUtcNow();
        int? recoveries = null;
        if (run.DeadlinePassed)
            await RunTransitions.ExpireAsync(db, work, fence.TenantId, fence.RunId, run.CancellationRequested, now, cancellationToken, fence.AgentInstanceId);
        else recoveries = await RunTransitions.RecoverAsync(db, work, fence.TenantId, fence.RunId, fence.AgentInstanceId, root, run.CancellationRequested,
            counted: !request.Shutdown, options.MaximumConsecutiveRecoveries, now, cancellationToken);
        await work.EndAsync(db, fence.Lease, cancellationToken);
        if (recoveries is { } count)
            await work.ScheduleAsync(db, fence.AgentInstanceId,
                request.Shutdown ? Due.Now : Due.After(AgentInstanceSource.RecoveryDelay(options, count)), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
