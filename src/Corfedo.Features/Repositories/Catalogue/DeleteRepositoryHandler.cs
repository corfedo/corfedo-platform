using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;
using Corfedo.Runtime.Scheduling.Events;

namespace Corfedo.Features.Repositories.Catalogue;

public sealed class DeleteRepositoryHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor invocation,
    TimeProvider time, PlatformEvents events, AuditLog audit, AuditSource source) : IOperationHandler<DeleteRepositoryRequest, DeleteRepositoryResponse>
{
    public async ValueTask<DeleteRepositoryResponse> Handle(DeleteRepositoryRequest request, CancellationToken cancellationToken)
    {
        var authority = invocation;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // The tenant access lock orders deletion with access changes.
        var access = await TenantAccessLock.AcquireAsync(db, authority.TenantId, cancellationToken);
        var repository = await RepositoryLock.AcquireAsync(db, authority.TenantId, request.RepositoryId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        if (repository is null || access is null || repository.Revision != request.ExpectedRevision)
            throw new OperationFailure(FailureCode.RevisionChanged, "Repository authority changed. Reload before deleting.");
        var before = RepositoryCatalogue.Entry.Of(repository);
        repository.Lifecycle = RepositoryLifecycle.Deleting;
        repository.IndexingEnabled = false;
        repository.DesiredGeneration = checked(repository.DesiredGeneration + 1);
        repository.Revision = checked(repository.Revision + 1);
        var now = time.GetUtcNow();
        db.RepositoryCleanupIntents.Add(new() { TenantId = repository.TenantId, RepositoryId = repository.RepositoryId,
            FenceRevision = repository.Revision, RequestedAt = now });
        // A deleted repository leaves every saved context, which changes each affected context.
        var contexts = db.SavedContextRepositories.Where(x => x.RepositoryId == repository.RepositoryId);
        var affected = await contexts.Select(x => x.ContextId).ToArrayAsync(cancellationToken);
        await db.SavedRepositoryContexts.Where(x => affected.Contains(x.ContextId))
            .ExecuteUpdateAsync(update => update.SetProperty(x => x.ChangedAt, now).SetProperty(x => x.Revision, x => x.Revision + 1), cancellationToken);
        var removed = await contexts.ExecuteDeleteAsync(cancellationToken);
        await RepositoryCatalogue.ContextsChangedAsync(db, repository.TenantId, affected, cancellationToken);
        await RepositoryCatalogue.RepositoryChangedAsync(db, events, repository.TenantId, repository.RepositoryId,
            before.Changes(RepositoryCatalogue.Entry.Of(repository)), cancellationToken);
        audit.Append(db, source, AuditActions.RepositoryDeleted.For(AuditRef.Repository(repository.RepositoryId, repository.CurrentName),
            new() { SavedContexts = removed }).WithTime(now));
        await events.PublishAsync(db, new RepositoryDeletionRequested { TenantId = repository.TenantId,
            RepositoryId = repository.RepositoryId, FenceRevision = repository.Revision }, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { RepositoryId = repository.RepositoryId, FenceRevision = repository.Revision, AccessRevision = access.Revision };
    }
}
