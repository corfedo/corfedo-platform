using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Runs;

/// <summary>
/// Persists the cancellation request of one of the actor's runs. In one transaction it cancels the instances that are not running and
/// resolves every open wait as cancelled and, when no instance is running, completes the run as cancelled; otherwise it journals the
/// cancel-requested state and asks the holders of the running instances to stop, which cancels their runs' tokens at their next renewal.
/// Another actor's run and a run of a conversation the channel does not see are not found; administrators end those with
/// <c>ai.traces.runs.cancel</c>.
/// </summary>
public sealed class CancelAgentRunHandler(CorfedoDbContext db, ICurrentActor invocation, RunProvenance provenance,
    TimeProvider time, AuditLog audit, AuditSource source, AgentRunWork work)
    : IOperationHandler<CancelAgentRunRequest, CancelAgentRunResponse>
{
    internal static readonly TimeSpan TransactionTimeout = TimeSpan.FromSeconds(5);

    public async ValueTask<CancelAgentRunResponse> Handle(CancelAgentRunRequest request, CancellationToken cancellationToken)
    {
        var (tenant, actor) = (invocation.TenantId, invocation.ActorId);
        var run = await db.AgentRuns.AsNoTracking().Where(x => x.Id == request.RunId)
            .Select(x => new { x.EffectiveActorId, Source = db.Conversations.Where(y => y.ConversationId == x.ConversationId).Select(y => y.Source).FirstOrDefault() })
            .SingleOrDefaultAsync(cancellationToken);
        if (run is null || run.EffectiveActorId != actor || !provenance.MaySee(run.Source))
            throw new OperationFailure(FailureCode.NotFound, "The run does not exist.");

        await using var transaction = await RunTransitions.BeginAsync(db, TransactionTimeout, cancellationToken);
        var outcome = await RequestAsync(db, work, audit, source, tenant, request.RunId, actor, time.GetUtcNow(), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Outcome = outcome };
    }

    /// <summary>
    /// The cancellation request inside the caller's transaction, which this saves; the caller commits. <paramref name="requestedBy"/> is the
    /// requesting actor, or null when the platform requests it.
    /// </summary>
    internal static async Task<CancelAgentRunOutcome> RequestAsync(CorfedoDbContext db, AgentRunWork work, AuditLog audit, AuditSource source,
        Guid tenant, Guid runId, Guid? requestedBy, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var run = await RunTransitions.LockRunAsync(db, tenant, runId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The run does not exist.");
        if (run.Terminal) return CancelAgentRunOutcome.AlreadyEnded;
        if (run.CancellationRequested) return CancelAgentRunOutcome.Requested;

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE ai.runs SET "CancellationRequestedAt" = {now}, "CancellationRequestedBy" = {requestedBy}, "StateRevision" = "StateRevision" + 1 WHERE "TenantId" = {tenant} AND "Id" = {runId}
            """, cancellationToken);
        var running = await RunTransitions.EndUnfinishedAsync(db, work, tenant, runId, AgentInstanceState.Cancelled, includeRunning: false, now,
            cancellationToken);
        await RunWaits.CancelOpenAsync(db, tenant, runId, now, cancellationToken);
        if (running.Length == 0) await RunTransitions.CompleteRunAsync(db, work, tenant, runId, AgentRunOutcome.Cancelled, null, now, cancellationToken);
        else
        {
            await RunTransitions.AppendAsync(db, work, tenant, runId, 0, [new RunStateChangedEvent { Status = AgentRunStatus.CancelRequested }], now,
                cancellationToken);
            await work.StopAsync(db, tenant, [], running, cancellationToken);
        }
        audit.Append(db, source, AuditActions.AiRunCancelRequested.For(AuditRef.Run(runId), new() { RunningInstances = running.Length }).WithTime(now));
        await db.SaveChangesAsync(cancellationToken);
        return running.Length == 0 ? CancelAgentRunOutcome.Cancelled : CancelAgentRunOutcome.Requested;
    }
}
