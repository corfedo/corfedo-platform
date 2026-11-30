using Corfedo.Ai.Runs;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;

namespace Corfedo.Ai.Execution.Recovery;

/// <summary>
/// Ends an open run past its deadline: its unfinished instances time out, their holders are asked to stop, and the run completes as
/// deadline-limited, or as cancelled when cancellation was requested.
/// </summary>
[Operation("ai.runs.expire", PlatformRole.AiExecutor)]
public sealed record ExpireAgentRun : ITenantSystemOperation<bool>
{
    public required Guid TenantId { get; init; }
    public required Guid RunId { get; init; }
}

public sealed class ExpireAgentRunHandler(CorfedoDbContext db, AgentExecutionOptions options, AgentRunWork work, TimeProvider time)
    : IOperationHandler<ExpireAgentRun, bool>
{
    public async ValueTask<bool> Handle(ExpireAgentRun request, CancellationToken cancellationToken)
    {
        var tenant = request.TenantId;
        await using var transaction = await RunTransitions.BeginAsync(db, options.TransactionTimeout, cancellationToken);
        var run = await RunTransitions.LockRunAsync(db, tenant, request.RunId, cancellationToken);
        if (run is not { Terminal: false, DeadlinePassed: true }) return false;
        await RunTransitions.ExpireAsync(db, work, tenant, request.RunId, run.CancellationRequested, time.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
