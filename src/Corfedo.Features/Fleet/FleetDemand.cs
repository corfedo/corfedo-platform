using Corfedo.Data.Context;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Work;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Fleet;

/// <summary>
/// Fleet's reconciliation demand on its Corfedo Work reconcile source (<see cref="FleetReconcileSources"/>), in the caller's open
/// transaction. A request creates the records of repositories that have none and resets their failure backoff, so new demand runs at once;
/// a request for a record a run holds is served by one follow-up run. Callers take the records' locks after the locks their transaction
/// already holds in fleet lock order (nodes, tenant, repository, routing). A transaction that requests several records requests them in one
/// call: the records are created and locked in ordinal order of their canonical keys, the order of every other request. Other areas raise
/// demand through events that Fleet consumes, never through this service.
/// </summary>
public sealed class FleetDemand(ReconcileOperations reconcile)
{
    private static readonly ReconcileRequest Request = new() { ResetBackoff = true };

    /// <summary>Requests a run of the repository's placement reconciliation.</summary>
    public Task RepositoryAsync(CorfedoDbContext db, Guid tenant, long repository, CancellationToken ct) =>
        RepositoriesAsync(db, [new() { TenantId = tenant, RepositoryId = repository }], ct);

    /// <summary>Requests a run of each repository's placement reconciliation, in one statement and one request.</summary>
    public async Task RepositoriesAsync(CorfedoDbContext db, IEnumerable<FleetRepositoryKey> repositories, CancellationToken ct)
    {
        var source = FleetReconcileSources.Repositories;
        FleetRepositoryKey[] keys = [.. repositories.Distinct().OrderBy(source.Key.Format, StringComparer.Ordinal)];
        if (keys.Length == 0) return;
        Guid[] tenants = [.. keys.Select(x => x.TenantId)];
        long[] ids = [.. keys.Select(x => x.RepositoryId)];
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO serving.repository_reconciliation ("TenantId", "RepositoryId", "Outcome")
            SELECT key."TenantId", key."RepositoryId", 0 FROM unnest({tenants}, {ids}) WITH ORDINALITY AS key("TenantId", "RepositoryId", "Order")
            ORDER BY key."Order"
            ON CONFLICT DO NOTHING
            """, ct);
        if ((await reconcile.RequestManyAsync(db.Database.WorkTransaction(), source, keys, Request, ct)).Count != keys.Length)
            throw new InvalidOperationException("Repository reconciliation could not be requested.");
    }

    /// <summary>
    /// Makes every repository record run once under a new serving policy, without writing the records. The caller calls it before its own
    /// row locks.
    /// </summary>
    public async Task PolicyChangedAsync(CorfedoDbContext db, CancellationToken ct) =>
        await reconcile.InvalidateAllAsync(db.Database.WorkTransaction(), FleetReconcileSources.Repositories, ct);
}
