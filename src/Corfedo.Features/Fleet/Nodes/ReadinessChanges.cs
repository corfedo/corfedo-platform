using Corfedo.Data.Context;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Changes;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Fleet.Nodes;

/// <summary>
/// A changed placement observation affects only its repository: its reconciliation becomes due and Gateways recapture its routes.
/// Node-wide fan-out is reserved for node-level eligibility changes.
/// </summary>
internal static class ReadinessChanges
{
    // The caller holds the node lock; reconciliation takes the node lock before its record, so the order matches.
    public static async Task RequestAsync(CorfedoDbContext db, FleetDemand demand, IReadOnlyCollection<(Guid TenantId, long RepositoryId)> repositories,
        CancellationToken ct)
    {
        if (repositories.Count == 0) return;
        var tenants = repositories.Select(x => x.TenantId).Distinct().ToArray();
        // Placement readiness is not routing authority; the hint carries the current tenant routing revision.
        var routing = await db.AcrossTenants(db.TenantRoutingStates).AsNoTracking()
            .Where(x => tenants.Contains(x.TenantId)).ToDictionaryAsync(x => x.TenantId, x => x.Revision, ct);
        await demand.RepositoriesAsync(db, repositories.Select(x => new FleetRepositoryKey { TenantId = x.TenantId, RepositoryId = x.RepositoryId }), ct);
        foreach (var (tenant, repository) in repositories.Order())
            ChangeFeed.Repository(db, ChangeKind.Routing, tenant, repository, routing.GetValueOrDefault(tenant));
    }
}
