using Corfedo.Data.Context;
using Corfedo.Data.Entities.Fleet;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Fleet.Reconciliation;

/// <summary>
/// Records a step's outcome on the record of its run. The step's transaction has guarded its run first (<see cref="FleetHold.GuardAsync"/>),
/// so the record is locked and still held by the run.
/// </summary>
internal static class FleetOutcomes
{
    /// <summary>The worker source name of fleet reconciliation's audited transitions.</summary>
    public const string AuditSource = "fleet-reconciliation";

    public static Task RepositoryAsync(CorfedoDbContext db, FleetRepositoryRun run, ReconciliationOutcome outcome, CancellationToken ct,
        FleetReplicaStatus? replicas = null, string? error = null) =>
        replicas is null ? db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE serving.repository_reconciliation SET "Outcome" = {(int)outcome}, "LastError" = {error}
            WHERE "TenantId" = {run.TenantId} AND "RepositoryId" = {run.RepositoryId}
            """, ct) : db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE serving.repository_reconciliation SET "Outcome" = {(int)outcome}, "LastError" = {error},
                "DesiredReplicaCount" = {replicas.Desired}, "ServingReadyReplicaCount" = {replicas.ServingReady},
                "TargetReadyReplicaCount" = {replicas.TargetReady}, "EligibleNodeCount" = {replicas.Eligible},
                "WaitingReason" = {(int)replicas.Reason}, "RetryAt" = {replicas.RetryAt}
            WHERE "TenantId" = {run.TenantId} AND "RepositoryId" = {run.RepositoryId}
            """, ct);
}

internal sealed record FleetReplicaStatus
{
    public int Desired { get; init; }
    public int ServingReady { get; init; }
    public int TargetReady { get; init; }
    public int Eligible { get; init; }
    public PlacementWaitingReason Reason { get; init; }
    public DateTimeOffset? RetryAt { get; init; }
}
