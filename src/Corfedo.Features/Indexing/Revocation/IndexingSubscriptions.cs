using Corfedo.Contracts.Repositories;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Work;

namespace Corfedo.Features.Indexing.Revocation;

/// <summary>Control's subscription to repository deletions, which revokes the deleted repository's builds.</summary>
public static class IndexingSubscriptions
{
    public const string Area = "indexing";

    [Subscription(Area)] public static readonly JobDefinition<RepositoryDeletionRequested> DeletionRequested = EventSubscriptions.Define<RepositoryDeletionRequested>(Area);
}

public sealed class IndexingEventHandler(OperationInvoker destination) : IEventHandler<RepositoryDeletionRequested>
{
    public async ValueTask HandleAsync(RepositoryDeletionRequested message, CancellationToken cancellationToken) =>
        await destination.InvokeSystemAsync(new RevokeDeletedRepositoryBuilds { TenantId = message.TenantId, RepositoryId = message.RepositoryId,
            FenceRevision = message.FenceRevision }, cancellationToken);
}
