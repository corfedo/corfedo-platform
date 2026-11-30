using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Changes;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Identity.ClientConnections;

/// <summary>
/// Removes a repository whose deletion was requested from every client connection's repository selection and announces each
/// changed connection. Invoked for the tenant of the event, bound to it; a repeat finds nothing to remove. Until it runs the
/// selection grants nothing, because access requires an active repository.
/// </summary>
[Operation("identity.client_connections.remove_repository", PlatformRole.Gateway)]
public sealed record RemoveRepositoryFromClientConnections : ITenantSystemOperation<bool>
{
    public required Guid TenantId { get; init; }
    public required long RepositoryId { get; init; }
}

public sealed class RemoveRepositoryFromClientConnectionsHandler(CorfedoDbContext db) : IOperationHandler<RemoveRepositoryFromClientConnections, bool>
{
    public async ValueTask<bool> Handle(RemoveRepositoryFromClientConnections request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var selecting = await (from selected in db.ClientConnectionRepositories
                               join connection in db.ClientConnections on selected.ClientConnectionId equals connection.ClientConnectionId
                               where selected.RepositoryId == request.RepositoryId
                               select new { connection.ClientConnectionId, connection.Revision }).ToArrayAsync(cancellationToken);
        await db.ClientConnectionRepositories.Where(x => x.RepositoryId == request.RepositoryId).ExecuteDeleteAsync(cancellationToken);
        // Held connections keep their remaining selection; each changed connection is announced to caches of its authority.
        foreach (var connection in selecting)
            ChangeFeed.Record(db, ChangeKind.ClientConnection, request.TenantId, connection.ClientConnectionId, connection.Revision);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return selecting.Length != 0;
    }
}
