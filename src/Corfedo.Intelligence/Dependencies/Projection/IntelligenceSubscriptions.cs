using Corfedo.Contracts.Fleet;
using Corfedo.Contracts.Indexing;
using Corfedo.Contracts.Repositories;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Work;

namespace Corfedo.Intelligence.Dependencies.Projection;

/// <summary>The Worker's subscriptions to repository events, which request and cancel a repository's dependency projection.</summary>
public static class IntelligenceSubscriptions
{
    public const string Area = "intelligence";

    [Subscription(Area)] public static readonly JobDefinition<IndexBuildAccepted> BuildAccepted = EventSubscriptions.Define<IndexBuildAccepted>(Area);
    [Subscription(Area)] public static readonly JobDefinition<RepositoryBuildPublished> BuildPublished = EventSubscriptions.Define<RepositoryBuildPublished>(Area);
    [Subscription(Area)] public static readonly JobDefinition<RepositoryDeletionRequested> DeletionRequested = EventSubscriptions.Define<RepositoryDeletionRequested>(Area);
}

public sealed class IntelligenceEventHandler(OperationInvoker destination) : IEventHandler<IndexBuildAccepted>, IEventHandler<RepositoryBuildPublished>,
    IEventHandler<RepositoryDeletionRequested>
{
    public async ValueTask HandleAsync(IndexBuildAccepted message, CancellationToken cancellationToken) =>
        await destination.InvokeSystemAsync(new RequestRepositoryProjection { TenantId = message.TenantId, RepositoryId = message.RepositoryId }, cancellationToken);

    public async ValueTask HandleAsync(RepositoryBuildPublished message, CancellationToken cancellationToken) =>
        await destination.InvokeSystemAsync(new RequestRepositoryProjection { TenantId = message.TenantId, RepositoryId = message.RepositoryId }, cancellationToken);

    public async ValueTask HandleAsync(RepositoryDeletionRequested message, CancellationToken cancellationToken) =>
        await destination.InvokeSystemAsync(new CancelRepositoryProjection { TenantId = message.TenantId, RepositoryId = message.RepositoryId }, cancellationToken);
}
