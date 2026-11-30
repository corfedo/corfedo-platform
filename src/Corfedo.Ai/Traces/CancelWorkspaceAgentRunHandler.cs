using Corfedo.Ai.Runs;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Traces;

/// <summary>
/// Ends a run of the tenant as cancelled for an administrator, whatever its channel: the run is found as the Every run scope finds it, then
/// in one transaction its cancellation is recorded with the caller as requester and the run completes as cancelled. Its running instances end
/// without waiting for their holders, which are asked to stop and whose later writes fail their state predicates; their admitted calls are
/// settled as interrupted at their estimates, reservations are released and open waits are cancelled.
/// </summary>
public sealed class CancelWorkspaceAgentRunHandler(CorfedoDbContext db, AgentTraceAccess traces, ICurrentActor invocation, TimeProvider time,
    AuditLog audit, AuditSource source, AgentRunWork work)
    : IOperationHandler<CancelWorkspaceAgentRunRequest, CancelWorkspaceAgentRunResponse>
{
    public async ValueTask<CancelWorkspaceAgentRunResponse> Handle(CancelWorkspaceAgentRunRequest request, CancellationToken cancellationToken)
    {
        // Without the Every run scope no run is visible to the caller here, so none is disclosed.
        if ((await traces.ScopesAsync(cancellationToken)).EveryRun == AgentTraceLevels.None)
            throw new OperationFailure(FailureCode.NotFound, "The run does not exist.");
        await TraceRuns.FindAsync(db, traces, request.RunId, AiTraceScope.All, cancellationToken);

        var (tenant, actor) = (invocation.TenantId, invocation.ActorId);
        await using var transaction = await RunTransitions.BeginAsync(db, CancelAgentRunHandler.TransactionTimeout, cancellationToken);
        var run = await RunTransitions.LockRunAsync(db, tenant, request.RunId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The run does not exist.");
        if (run.Terminal) return new() { Outcome = CancelAgentRunOutcome.AlreadyEnded };

        var now = time.GetUtcNow();
        var running = await RunTransitions.RunningAsync(db, tenant, request.RunId, cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ai.runs SET "CancellationRequestedAt" = {now}, "CancellationRequestedBy" = {actor}, "StateRevision" = "StateRevision" + 1
            WHERE "TenantId" = {tenant} AND "Id" = {request.RunId}
            """, cancellationToken);
        await RunTransitions.CompleteRunAsync(db, work, tenant, request.RunId, AgentRunOutcome.Cancelled, null, now, cancellationToken);
        audit.Append(db, source, AuditActions.AiRunCancelRequested.For(AuditRef.Run(request.RunId), new() { RunningInstances = running.Length }).WithTime(now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Outcome = CancelAgentRunOutcome.Cancelled };
    }
}
