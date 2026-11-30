using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Fleet;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Fleet.NodeChanges;
using Corfedo.Features.Fleet.Nodes;
using Corfedo.Runtime.Changes;
using Corfedo.Data.Entities.System;
using Corfedo.Work;

namespace Corfedo.Features.Fleet.Health;

[Operation("fleet.node_health.scan", PlatformRole.Control)]
public sealed record ScanNodeHealth : IInstallationOperation<string[]> { public string AfterNodeId { get; init; } = ""; }
[Operation("fleet.node_health.assess", PlatformRole.Control)]
public sealed record AssessNodeHealth : IInstallationOperation<bool> { public required string NodeId { get; init; } }

public sealed class ScanNodeHealthHandler(CorfedoDbContext db, FleetPolicy policy) : IOperationHandler<ScanNodeHealth, string[]>
{
    /// <summary>Node IDs per page; a shorter page is the last.</summary>
    public const int PageSize = 100;

    public async ValueTask<string[]> Handle(ScanNodeHealth request, CancellationToken cancellationToken)
    {
        // Every page records the observation: it is current before any node of the page is assessed, and Gateways, which trust stored
        // routability only while Control observes, keep routing however long a sweep of a large fleet takes.
        await FleetObservationWindow.RecordAsync(db, policy, cancellationToken);
        ChangeFeed.Record(db, ChangeKind.FleetObservation, null, null, 1);
        await db.SaveChangesAsync(cancellationToken);
        return await db.EngineNodes.Select(x => x.NodeId)
            .Where(id => id.CompareTo(request.AfterNodeId) > 0).OrderBy(id => id).Take(PageSize).ToArrayAsync(cancellationToken);
    }
}

public sealed class AssessNodeHealthHandler(CorfedoDbContext db, FleetPolicy policy, JobOperations jobs) : IOperationHandler<AssessNodeHealth, bool>
{
    public async ValueTask<bool> Handle(AssessNodeHealth request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '2s'", cancellationToken);
        await EngineNodes.LockAsync(db, request.NodeId, cancellationToken);
        var node = await db.EngineNodes.SingleOrDefaultAsync(x => x.NodeId == request.NodeId, cancellationToken);
        if (node is null) return false;
        var now = await FleetDatabaseClock.ReadAsync(db, cancellationToken);
        var changed = false;
        var routable = false;
        if (node.Role == EngineNodeRole.Search)
        {
            var admitted = await EngineNodeFences.AdmittedNodes(db).AnyAsync(x => x.Node.NodeId == node.NodeId, cancellationToken);
            var heartbeat = (await FleetObservationWindow.ReadAsync(db, policy, now, cancellationToken)).Effective(node.LastHeartbeatAt);
            var health = !admitted ? EngineNodeHealth.Missing
                : heartbeat > now - policy.HeartbeatTimeout ? EngineNodeHealth.Healthy
                : heartbeat > now - policy.HeartbeatTimeout - policy.MissingGrace ? EngineNodeHealth.Stale : EngineNodeHealth.Missing;
            changed |= node.Health != health;
            node.Health = health;
            var manifest = await db.NodeManifests.AsNoTracking().SingleOrDefaultAsync(x => x.NodeId == node.NodeId, cancellationToken);
            routable = policy.Routable(node, admitted, manifest, now);
        }
        changed |= node.Routable != routable;
        node.Routable = routable;
        if (!changed) return false;
        await NodeChangeWork.RecordAsync(db, jobs, node, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
