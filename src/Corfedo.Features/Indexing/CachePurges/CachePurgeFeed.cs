using System.Data;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Engine;
using Corfedo.Features.Fleet.Nodes;
using Microsoft.EntityFrameworkCore;
using PurgeRow = Corfedo.Data.Entities.Indexing.CachePurge;

namespace Corfedo.Features.Indexing.CachePurges;

/// <summary>
/// The purge feed indexers apply to their repository caches. Appends serialize on the table, so sequences become visible in
/// increasing order and a reader's position never passes an entry that commits later. Retention keeps the newest entry, so the
/// latest sequence survives it.
/// </summary>
public static class CachePurgeFeed
{
    /// <summary>Appends a purge of one repository, or of every repository of the tenant, in the caller's transaction.</summary>
    public static async Task AppendAsync(CorfedoDbContext db, Guid tenantId, long? repositoryId, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE indexing.cache_purges IN EXCLUSIVE MODE", cancellationToken);
        db.CachePurges.Add(new PurgeRow { TenantId = tenantId, RepositoryId = repositoryId });
    }
}

[Operation("indexing.cache_purges.list", PlatformRole.Control)]
public sealed record ListCachePurges : IInstallationOperation<ListCachePurgesResponse>
{
    public required EngineCaller Caller { get; init; }
    public required ListCachePurgesRequest Input { get; init; }
}

/// <summary>
/// Reads the feed after an indexer's position for its current registration. Without a position it returns only the latest
/// sequence. A position older than the retained feed, or beyond its latest entry (a reset feed), has expired.
/// </summary>
public sealed class ListCachePurgesHandler(CorfedoDbContext db) : IOperationHandler<ListCachePurges, ListCachePurgesResponse>
{
    private const uint MaximumPageSize = 1000;

    public async ValueTask<ListCachePurgesResponse> Handle(ListCachePurges request, CancellationToken cancellationToken)
    {
        var input = request.Input;
        var incarnation = EngineNodes.Incarnation(input.Node);
        if (input.PageSize == 0) throw new OperationFailure(FailureCode.InvalidArgument, "A page size is required.");
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var node = await db.EngineNodes.AsNoTracking().SingleOrDefaultAsync(x => x.NodeId == input.Node.NodeId, cancellationToken);
        // A node between a fence and its next registration retries on its next interval.
        if (node is not { Role: EngineNodeRole.Indexer } || node.Incarnation != incarnation)
            throw new OperationFailure(FailureCode.Unavailable, "The indexer registration is not current.");
        var now = await BuildCompletions.NowAsync(db, cancellationToken);
        EngineNodeFences.RequireBound(request.Caller, node, now);
        // Reviewed cross-tenant read: the feed is the same for every indexer and carries identities only.
        var feed = db.AcrossTenants(db.CachePurges).AsNoTracking();
        var bounds = await feed.GroupBy(_ => 1).Select(x => new { Oldest = x.Min(p => p.Sequence), Latest = x.Max(p => p.Sequence) })
            .SingleOrDefaultAsync(cancellationToken);
        var latest = (ulong)(bounds?.Latest ?? 0);
        var response = new ListCachePurgesResponse { LatestSequence = latest };
        if (!input.HasAfterSequence) return response;
        var after = input.AfterSequence;
        if (after > latest || bounds is not null && after + 1 < (ulong)bounds.Oldest)
        {
            response.PositionExpired = true;
            return response;
        }
        var size = (int)Math.Min(input.PageSize, MaximumPageSize);
        var page = await feed.Where(x => x.Sequence > (long)after).OrderBy(x => x.Sequence).Take(size + 1).ToArrayAsync(cancellationToken);
        response.More = page.Length > size;
        foreach (var row in page.Take(size))
        {
            var purge = new CachePurge { Sequence = (ulong)row.Sequence, TenantId = EngineGuid.ToBytes(row.TenantId) };
            if (row.RepositoryId is { } repository) purge.RepositoryId = (ulong)repository;
            response.Purges.Add(purge);
        }
        return response;
    }
}
