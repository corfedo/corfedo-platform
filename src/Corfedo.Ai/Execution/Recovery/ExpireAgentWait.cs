using Corfedo.Ai.Runs.Tools;
using Corfedo.Ai.Runs;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Execution.Recovery;

/// <summary>
/// Expires an open wait past its deadline in an open run. A client tool call receives <c>client_unresponsive</c>, which also makes the
/// run's later client tool calls fail until the caller submits an accepted result; a subagent's subtree is cancelled and the parent
/// receives <c>subagent_timed_out</c>. The run continues. A wait whose deadline is its instance's own deadline is left to the expiry
/// that cancels the instance (its parent's subagent wait, or the run's deadline for the root), so a caller is not held unresponsive and a
/// subagent is not resumed for a deadline that ends it anyway.
/// </summary>
[Operation("ai.waits.expire", PlatformRole.AiExecutor)]
public sealed record ExpireAgentWait : ITenantSystemOperation<bool>
{
    public required Guid TenantId { get; init; }
    public required Guid RunId { get; init; }
    public required Guid WaitId { get; init; }
}

public sealed class ExpireAgentWaitHandler(CorfedoDbContext db, AgentExecutionOptions options, AgentRunWork work, TimeProvider time)
    : IOperationHandler<ExpireAgentWait, bool>
{
    private sealed class ExpiredWait
    {
        public short Kind { get; set; }
        public Guid? ChildInstanceId { get; set; }
        public bool InstanceDeadline { get; set; }
    }

    public async ValueTask<bool> Handle(ExpireAgentWait request, CancellationToken cancellationToken)
    {
        var tenant = request.TenantId;
        await using var transaction = await RunTransitions.BeginAsync(db, options.TransactionTimeout, cancellationToken);
        var run = await RunTransitions.LockRunAsync(db, tenant, request.RunId, cancellationToken);
        // Past the run's deadline the run expires as a whole; after a cancellation request its waits are already resolved.
        if (run is null || !run.Open) return false;
        var wait = (await db.Database.SqlQuery<ExpiredWait>($"""
            SELECT w."Kind", w."ChildInstanceId", w."Deadline" >= i."Deadline" AS "InstanceDeadline" FROM ai.waits w
            JOIN ai.agent_instances i ON i."TenantId" = w."TenantId" AND i."AgentInstanceId" = w."AgentInstanceId"
            WHERE w."TenantId" = {tenant} AND w."RunId" = {request.RunId} AND w."WaitId" = {request.WaitId} AND w."State" = {(int)AgentWaitState.Open}
                AND w."Deadline" <= clock_timestamp()
            """).ToListAsync(cancellationToken)).SingleOrDefault();
        if (wait is null || wait.InstanceDeadline) return false;
        var now = time.GetUtcNow();
        if (wait is { Kind: RunWaits.SubagentKind, ChildInstanceId: { } child })
            await RunWaits.TimeOutSubagentAsync(db, work, tenant, request.RunId, request.WaitId, child, now, cancellationToken);
        else await RunWaits.ResolveAsync(db, work, tenant, request.RunId, request.WaitId, AgentWaitOutcome.TimedOut,
            ToolResults.Failure(RunWaits.ClientUnresponsive, "The caller did not return a result in time; the call was not completed."),
            RunWaits.ClientUnresponsive, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
