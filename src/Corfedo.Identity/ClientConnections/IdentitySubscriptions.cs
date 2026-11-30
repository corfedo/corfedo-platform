using Corfedo.Contracts.Repositories;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Work;

namespace Corfedo.Identity.ClientConnections;

/// <summary>The Gateway's subscription to repository deletions, which removes the repository from client connections.</summary>
public static class IdentitySubscriptions
{
    public const string Area = "identity";

    [Subscription(Area)] public static readonly JobDefinition<RepositoryDeletionRequested> DeletionRequested = EventSubscriptions.Define<RepositoryDeletionRequested>(Area);
}

public sealed class IdentityEventHandler(OperationInvoker destination) : IEventHandler<RepositoryDeletionRequested>
{
    public async ValueTask HandleAsync(RepositoryDeletionRequested message, CancellationToken cancellationToken) =>
        await destination.InvokeSystemAsync(new RemoveRepositoryFromClientConnections { TenantId = message.TenantId, RepositoryId = message.RepositoryId }, cancellationToken);
}
