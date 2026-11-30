using System.Data;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Fleet;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Features.Fleet.Nodes;
using Corfedo.Features.Fleet.Serving;
using Corfedo.Features.Indexing;
using Corfedo.Features.Repositories;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;
using Corfedo.Runtime.Audit;
using Corfedo.Features.Engine;
using Corfedo.Features.Fleet.Reconciliation;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Features.Indexing.Claims;

namespace Corfedo.Features.Fleet.Publication;

[Operation("fleet.repository_builds.publish", PlatformRole.Control)]
public sealed record PublishRepositoryBuild : ITenantSystemOperation<bool>
{
    public Guid TenantId => Run.TenantId;
    public required FleetRepositoryRun Run { get; init; }
}

public sealed class PublishRepositoryBuildHandler(CorfedoDbContext db, FleetPolicy policy, PlatformEvents events, AuditLog audit, FleetDemand demand)
    : IOperationHandler<PublishRepositoryBuild, bool>
{
    public async ValueTask<bool> Handle(PublishRepositoryBuild request, CancellationToken cancellationToken)
    {
        var run = request.Run;
        var nodeIds = await db.DesiredPlacements.AsNoTracking().Where(x => x.RepositoryId == run.RepositoryId && x.Kind == IndexArtifactKind.Shard)
            .Select(x => x.NodeId).Distinct().ToArrayAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '2s'", cancellationToken);
        var nodes = await FleetTransitions.LockNodesAsync(db, nodeIds, cancellationToken);
        await TenantAccessLock.AcquireSharedAsync(db, run.TenantId, cancellationToken);
        var repository = await RepositoryLock.AcquireAsync(db, run.TenantId, run.RepositoryId, cancellationToken);
        var servingPolicy = await ServingPolicyAuthority.LockAsync(db, run.PolicyRevision, cancellationToken);
        if (servingPolicy is null) return false;
        var build = await db.IndexBuilds.SingleOrDefaultAsync(x => x.RepositoryId == run.RepositoryId && x.BuildId == run.TargetBuildId, cancellationToken);
        var publication = await db.RepositoryPublications.SingleOrDefaultAsync(x => x.RepositoryId == run.RepositoryId, cancellationToken);
        if (repository is not { Lifecycle: RepositoryLifecycle.Active, IndexingEnabled: true } || build is null
            || publication is null || publication.TargetBuildId != run.TargetBuildId || publication.ServingBuildId == run.TargetBuildId
            || build.Generation != repository.DesiredGeneration || !await BuildClaims.TenantActiveAsync(db, cancellationToken)) return false;
        var artifacts = await db.IndexArtifacts.AsNoTracking().Where(x => x.BuildId == build.BuildId).ToArrayAsync(cancellationToken);
        if (!AcceptedArtifacts.Complete(build, artifacts)) return false;
        var desired = await db.DesiredPlacements.AsNoTracking().Where(x => x.RepositoryId == run.RepositoryId && x.Kind == IndexArtifactKind.Shard).ToArrayAsync(cancellationToken);
        if (desired.Any(x => !nodeIds.Contains(x.NodeId))) return false;
        var observed = await db.ObservedPlacements.AsNoTracking().Where(x => x.BuildId == build.BuildId).ToArrayAsync(cancellationToken);
        var manifests = await db.NodeManifests.AsNoTracking().Where(x => nodeIds.Contains(x.NodeId)).ToArrayAsync(cancellationToken);
        await run.Hold.GuardAsync(db, cancellationToken);
        var now = await FleetDatabaseClock.ReadAsync(db, cancellationToken);
        var window = await FleetObservationWindow.ReadAsync(db, policy, now, cancellationToken);
        // A cutover replaces the retained build, so it waits until the current retained copies are no longer desired.
        if (RepositoryPlacementPlan.RetentionEnd(publication) > now) return false;
        var admitted = await EngineNodeFences.AdmittedNodes(db).Where(x => nodeIds.Contains(x.Node.NodeId)).Select(x => x.Node.NodeId).ToArrayAsync(cancellationToken);
        var ready = nodes.Where(node => admitted.Contains(node.NodeId) && EngineCompatibility.Serves(node, artifacts) && FleetTransitions.Ready(policy, [node], manifests, artifacts, desired, observed, now, window)).ToArray();
        if (ready.Length < servingPolicy.ReplicaCount) return false;
        var detail = new BuildPublishedDetail { Commit = build.PinnedCommit, PreviousBuild = publication.ServingBuildId };
        // Only the former serving build's existing copies are retained; reconciliation never creates historical replicas. A former
        // serving build the pinned engine no longer reads has no copies and serves no read, so nothing is retained.
        var former = publication.ServingBuildId is { } formerId
            ? await db.IndexBuilds.AsNoTracking().SingleOrDefaultAsync(x => x.BuildId == formerId, cancellationToken) : null;
        publication.RetainedBuildId = former is not null && AcceptedArtifacts.IsServable(former) ? former.BuildId : null;
        publication.RetainUntil = publication.RetainedBuildId is null ? null : now.AddSeconds(servingPolicy.RetentionSeconds);
        publication.ServingBuildId = build.BuildId; publication.ServingCommittedAt = build.CommittedAt;
        publication.PublishedAt = now; publication.PublishedPolicyRevision = servingPolicy.Revision;
        publication.PublishedReplicaCount = servingPolicy.ReplicaCount; publication.PublishedRetentionSeconds = servingPolicy.RetentionSeconds;
        await FleetTransitions.AdvanceRoutingAsync(db, run.TenantId, run.RepositoryId, cancellationToken);
        audit.Append(db, AuditSource.Worker(await audit.SystemActorAsync(db, cancellationToken), FleetOutcomes.AuditSource, run.TenantId),
            AuditActions.BuildPublished.For(AuditRef.Build(build.BuildId), detail).WithRepository(repository).WithRequester(build).WithTime(now));
        await FleetOutcomes.RepositoryAsync(db, run, ReconciliationOutcome.Converged, cancellationToken);
        // Cutover changes retained demand and replica diagnostics; its follow-up run cannot depend on an assignment watcher.
        await demand.RepositoryAsync(db, run.TenantId, run.RepositoryId, cancellationToken);
        await events.PublishAsync(db, new RepositoryBuildPublished { TenantId = run.TenantId, RepositoryId = run.RepositoryId, BuildId = build.BuildId }, cancellationToken);
        await db.SaveChangesAsync(cancellationToken); await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
