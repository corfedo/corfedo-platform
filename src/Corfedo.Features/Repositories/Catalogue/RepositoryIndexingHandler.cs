using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Scheduling.Events;

namespace Corfedo.Features.Repositories.Catalogue;

/// <summary>
/// Turns a repository's indexing on or off. Claims, leases, completions and change checks require indexing to be on, so turning it off
/// stops current work without changing builds or the publication.
/// </summary>
public sealed class SetRepositoryIndexingHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor invocation, AuditLog audit,
    AuditSource source, PlatformEvents events) : IOperationHandler<SetRepositoryIndexingRequest, SetRepositoryIndexingResponse>
{
    public async ValueTask<SetRepositoryIndexingResponse> Handle(SetRepositoryIndexingRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireSharedAsync(db, invocation.TenantId, cancellationToken);
        var repository = await RepositoryLock.AcquireAsync(db, invocation.TenantId, request.RepositoryId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        if (repository is not { Lifecycle: RepositoryLifecycle.Active } || repository.Revision != request.ExpectedRevision)
            throw new OperationFailure(FailureCode.RevisionChanged, "The repository changed. Reload and try again.");
        if (repository.IndexingEnabled != request.Enabled)
        {
            repository.IndexingEnabled = request.Enabled;
            repository.Revision = checked(repository.Revision + 1);
            var action = request.Enabled ? AuditActions.RepositoryIndexingEnabled : AuditActions.RepositoryIndexingDisabled;
            audit.Append(db, source, action.For(AuditRef.Repository(repository.RepositoryId, repository.CurrentName)));
            await RepositoryCatalogue.RepositoryChangedAsync(db, events, repository.TenantId, repository.RepositoryId,
                RepositoryCatalogueChanges.Indexing, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        else await transaction.CommitAsync(cancellationToken);
        return new() { IndexingEnabled = repository.IndexingEnabled, Revision = repository.Revision };
    }
}
