using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Fleet;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Fleet.Reconciliation;

[Operation("fleet.repository_work.wake", PlatformRole.Control)]
public sealed record WakeFleetRepository : ITenantSystemOperation<bool> { public required Guid TenantId { get; init; } public long RepositoryId { get; init; } }
/// <summary>Wakes one page of the repositories a node change affects; returns the cursor of the next page, or 0 after the last.</summary>
[Operation("fleet.node_repositories.wake", PlatformRole.Control)]
public sealed record WakeNodeRepositories : IInstallationOperation<long>
{
    public required string NodeId { get; init; }
    public long AfterRepositoryId { get; init; }
}
public sealed class WakeFleetRepositoryHandler(CorfedoDbContext db, FleetDemand demand) : IOperationHandler<WakeFleetRepository, bool>
{
    public async ValueTask<bool> Handle(WakeFleetRepository request, CancellationToken cancellationToken)
    {
        var repository = await db.Repositories.AsNoTracking().SingleOrDefaultAsync(x => x.RepositoryId == request.RepositoryId, cancellationToken);
        if (repository is null) return false;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await demand.RepositoryAsync(db, repository.TenantId, repository.RepositoryId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}

public sealed class WakeNodeRepositoriesHandler(CorfedoDbContext db, FleetDemand demand) : IOperationHandler<WakeNodeRepositories, long>
{
    private const int PageSize = 100;

    public async ValueTask<long> Handle(WakeNodeRepositories request, CancellationToken cancellationToken)
    {
        // Reviewed node-change fanout over stored ownership: the node's placements plus pending capacity demand, paged by canonical
        // identity. The page's catalogued repositories are requested in one bulk request.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var page = await db.Database.SqlQuery<AffectedRepository>($"""
            SELECT affected."TenantId", affected."RepositoryId",
                EXISTS (SELECT 1 FROM catalog.repositories AS repository
                        WHERE repository."TenantId" = affected."TenantId" AND repository."RepositoryId" = affected."RepositoryId") AS "Catalogued"
            FROM (
                SELECT "TenantId", "RepositoryId" FROM serving.desired_placements WHERE "NodeId" = {request.NodeId}
                UNION
                SELECT "TenantId", "RepositoryId" FROM serving.repository_reconciliation
                WHERE "Outcome" IN ({(int)ReconciliationOutcome.WaitingForCapacity}, {(int)ReconciliationOutcome.Unavailable})
            ) AS affected
            WHERE affected."RepositoryId" > {request.AfterRepositoryId} ORDER BY affected."RepositoryId" LIMIT {PageSize}
            """).ToArrayAsync(cancellationToken);
        await demand.RepositoriesAsync(db, page.Where(x => x.Catalogued)
            .Select(x => new FleetRepositoryKey { TenantId = x.TenantId, RepositoryId = x.RepositoryId }), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return page.Length == PageSize ? page[^1].RepositoryId : 0;
    }

    private sealed record AffectedRepository
    {
        public Guid TenantId { get; init; }
        public long RepositoryId { get; init; }
        public bool Catalogued { get; init; }
    }
}
