using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Repositories;
using Corfedo.Features.Fleet.Publication;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Work;

namespace Corfedo.Features.Fleet.Reconciliation;

/// <summary>Control's subscriptions to build and repository events, which wake the repository's placements.</summary>
public static class FleetSubscriptions
{
    public const string Area = "fleet";

    [Subscription(Area)] public static readonly JobDefinition<IndexBuildAccepted> BuildAccepted = EventSubscriptions.Define<IndexBuildAccepted>(Area);
    [Subscription(Area)] public static readonly JobDefinition<IndexBuildRequested> BuildRequested = EventSubscriptions.Define<IndexBuildRequested>(Area);
    [Subscription(Area)] public static readonly JobDefinition<RepositoryDeletionRequested> DeletionRequested = EventSubscriptions.Define<RepositoryDeletionRequested>(Area);
}

public sealed class FleetEventHandler(OperationInvoker destination) : IEventHandler<IndexBuildAccepted>, IEventHandler<IndexBuildRequested>,
    IEventHandler<RepositoryDeletionRequested>
{
    // An accepted build is the repository's new publication target.
    public async ValueTask HandleAsync(IndexBuildAccepted message, CancellationToken cancellationToken) =>
        await destination.InvokeSystemAsync(new WakeFleetRepository { TenantId = message.TenantId, RepositoryId = message.RepositoryId }, cancellationToken);

    // A requested build changes which builds the repository's placements retain.
    public async ValueTask HandleAsync(IndexBuildRequested message, CancellationToken cancellationToken) =>
        await destination.InvokeSystemAsync(new WakeFleetRepository { TenantId = message.TenantId, RepositoryId = message.RepositoryId }, cancellationToken);

    public async ValueTask HandleAsync(RepositoryDeletionRequested message, CancellationToken cancellationToken) =>
        await destination.InvokeSystemAsync(new WithdrawDeletedRepository { TenantId = message.TenantId, RepositoryId = message.RepositoryId,
            FenceRevision = message.FenceRevision }, cancellationToken);
}
