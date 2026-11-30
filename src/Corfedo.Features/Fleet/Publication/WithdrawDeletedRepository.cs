using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Repositories;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Fleet.Publication;

/// <summary>
/// Withdraws a repository whose deletion was requested from serving: clears its serving and retained builds, requests reconciliation
/// of its placements and advances the tenant's routing revision. Invoked for the tenant of the event, bound to it. An event whose fence
/// revision is no longer the deleting repository's revision, or whose repository is gone, changes nothing. Publication and access already
/// require an active repository, so until this runs the repository can be neither published nor read.
/// </summary>
[Operation("fleet.repository_deletion.withdraw", PlatformRole.Control)]
public sealed record WithdrawDeletedRepository : ITenantSystemOperation<bool>
{
    public required Guid TenantId { get; init; }
    public required long RepositoryId { get; init; }
    public required long FenceRevision { get; init; }
}

public sealed class WithdrawDeletedRepositoryHandler(CorfedoDbContext db, FleetDemand demand) : IOperationHandler<WithdrawDeletedRepository, bool>
{
    public async ValueTask<bool> Handle(WithdrawDeletedRepository request, CancellationToken cancellationToken)
    {
        var tenant = request.TenantId;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireSharedAsync(db, tenant, cancellationToken);
        var repository = await RepositoryLock.AcquireAsync(db, tenant, request.RepositoryId, cancellationToken);
        if (repository is not { Lifecycle: RepositoryLifecycle.Deleting } || repository.Revision != request.FenceRevision) return false;
        var publication = await db.RepositoryPublications.SingleOrDefaultAsync(x => x.RepositoryId == repository.RepositoryId, cancellationToken);
        if (publication is not null)
        {
            publication.ServingBuildId = null; publication.ServingCommittedAt = null; publication.RetainedBuildId = null; publication.RetainUntil = null;
        }
        await demand.RepositoryAsync(db, tenant, repository.RepositoryId, cancellationToken);
        await FleetTransitions.AdvanceRoutingAsync(db, tenant, repository.RepositoryId, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
