using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Indexing.CachePurges;
using Corfedo.Features.Repositories;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Persistence;

namespace Corfedo.Features.Indexing.Revocation;

/// <summary>
/// Supersedes the unfinished builds of a repository whose deletion was requested and revokes their open attempts, releasing their
/// completion capacity, and appends the repository to the cache purge feed. Invoked for the tenant of the event, bound to it. An event whose fence revision is no longer the deleting
/// repository's revision, or whose repository is gone, changes nothing. Claims, completions and leases already require an active
/// repository, so until this runs a reported completion is fenced instead of accepted.
/// </summary>
[Operation("indexing.repository_deletion.revoke", PlatformRole.Control)]
public sealed record RevokeDeletedRepositoryBuilds : ITenantSystemOperation<bool>
{
    public required Guid TenantId { get; init; }
    public required long RepositoryId { get; init; }
    public required long FenceRevision { get; init; }
}

public sealed class RevokeDeletedRepositoryBuildsHandler(CorfedoDbContext db, AuditLog audit) : IOperationHandler<RevokeDeletedRepositoryBuilds, bool>
{
    /// <summary>The worker source name of the revocations' audit entries.</summary>
    public const string Source = "repository-deletion";

    public async ValueTask<bool> Handle(RevokeDeletedRepositoryBuilds request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireSharedAsync(db, request.TenantId, cancellationToken);
        var repository = await RepositoryLock.AcquireAsync(db, request.TenantId, request.RepositoryId, cancellationToken);
        if (repository is not { Lifecycle: RepositoryLifecycle.Deleting } || repository.Revision != request.FenceRevision) return false;
        var source = AuditSource.Worker(await audit.SystemActorAsync(db, cancellationToken), Source, request.TenantId);
        await CompletionInvalidation.RevokeRepositoryAsync(db, audit, source, repository, cancellationToken);
        await CachePurgeFeed.AppendAsync(db, request.TenantId, request.RepositoryId, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
