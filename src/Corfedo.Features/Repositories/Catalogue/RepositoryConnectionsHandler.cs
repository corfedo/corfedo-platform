using System.Data;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Sources.Connections;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Repositories.Catalogue;

public sealed class ListRepositoryConnectionsHandler(CorfedoDbContext db) : IOperationHandler<ListRepositoryConnectionsRequest, ListRepositoryConnectionsResponse>
{
    public async ValueTask<ListRepositoryConnectionsResponse> Handle(ListRepositoryConnectionsRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var repository = await db.Repositories.AsNoTracking()
            .SingleOrDefaultAsync(x => x.RepositoryId == request.RepositoryId && x.Lifecycle == RepositoryLifecycle.Active, cancellationToken)
            ?? throw new OperationFailure(FailureCode.PermissionDenied, "The repository is not available in this tenant.");
        // The same order and conditions as a build's choice of connection.
        var linked = await (from link in db.RepositoryConnections.AsNoTracking()
            join connection in db.ForgeConnections.AsNoTracking()
                on new { link.TenantId, link.ForgeConnectionId } equals new { connection.TenantId, connection.ForgeConnectionId }
            where link.RepositoryId == repository.RepositoryId
            orderby link.MissingSince != null, link.Priority, connection.ForgeConnectionId
            select new { connection.ForgeConnectionId, connection.Name, connection.Provider, connection.Enabled, link.Eligible, link.MissingSince,
                SameForge = connection.Provider == repository.Provider && connection.ForgeOrigin == repository.ForgeOrigin })
            .ToArrayAsync(cancellationToken);
        var used = linked.FirstOrDefault(x => x.Eligible && x.Enabled && x.SameForge)?.ForgeConnectionId;
        return new()
        {
            Connections = Array.AsReadOnly(linked.Select(x => new RepositoryConnectionEntry { ForgeConnectionId = x.ForgeConnectionId, Name = x.Name,
                Provider = SourceValues.Provider(x.Provider), Enabled = x.Enabled, UsedForBuilds = x.ForgeConnectionId == used, MissingSince = x.MissingSince }).ToArray())
        };
    }
}
