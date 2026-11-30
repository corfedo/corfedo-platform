using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Execution.Recovery;

public sealed record AgentRecoveryCandidate
{
    public required Guid TenantId { get; init; }
    public required Guid RunId { get; init; }
    public Guid? WaitId { get; init; }
}

/// <summary>Finds open runs past their deadline and open waits past theirs, across tenants.</summary>
[Operation("ai.instances.scan_recovery", PlatformRole.AiExecutor)]
public sealed record ScanAgentRecovery : IInstallationOperation<AgentRecoveryCandidate[]>;

public sealed class ScanAgentRecoveryHandler(CorfedoDbContext db) : IOperationHandler<ScanAgentRecovery, AgentRecoveryCandidate[]>
{
    // Candidates per kind and sweep; the next sweep continues.
    private const int Limit = 100;

    public async ValueTask<AgentRecoveryCandidate[]> Handle(ScanAgentRecovery request, CancellationToken cancellationToken)
    {
        // Reviewed cross-tenant scan: each candidate is recovered in its own tenant-bound invocation that rechecks its predicate.
        var overdue = await db.Database.SqlQuery<AgentRecoveryCandidate>($"""
            SELECT "TenantId", "Id" AS "RunId", NULL::uuid AS "WaitId" FROM ai.runs
            WHERE "Outcome" IS NULL AND "Deadline" <= clock_timestamp() ORDER BY "Deadline" LIMIT {Limit}
            """).ToListAsync(cancellationToken);
        var waits = await db.Database.SqlQuery<AgentRecoveryCandidate>($"""
            SELECT w."TenantId", w."RunId", w."WaitId" FROM ai.waits w
            JOIN ai.runs r ON r."TenantId" = w."TenantId" AND r."Id" = w."RunId"
            WHERE w."State" = {(int)AgentWaitState.Open} AND w."Deadline" <= clock_timestamp() AND r."Outcome" IS NULL ORDER BY w."Deadline" LIMIT {Limit}
            """).ToListAsync(cancellationToken);
        return [.. overdue, .. waits];
    }
}
