using Corfedo.Contracts.Repositories;
using Corfedo.Features.Fleet.Reconciliation;
using Corfedo.Runtime.Execution;
using Corfedo.Features.Indexing.Revocation;

namespace Corfedo.Testing.Hosting.Events;

/// <summary>
/// Delivers a repository deletion event to the Fleet and Indexing subscribers that the Control role runs, for test processes that do not
/// run their subscriptions.
/// </summary>
public static class RepositoryDeletionEvents
{
    public static async Task DeliverAsync(OperationInvoker control, Guid tenant, long repository, long fenceRevision,
        CancellationToken cancellationToken = default)
    {
        var message = new RepositoryDeletionRequested { TenantId = tenant, RepositoryId = repository, FenceRevision = fenceRevision };
        await new IndexingEventHandler(control).HandleAsync(message, cancellationToken);
        await new FleetEventHandler(control).HandleAsync(message, cancellationToken);
    }
}
