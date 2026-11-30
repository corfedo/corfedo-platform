using System.Data;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Fleet.Nodes;
using Corfedo.Features.Fleet.Serving;
using Corfedo.Features.Repositories;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Engine;
using Corfedo.Features.Indexing.Claims;

namespace Corfedo.Features.Fleet.Reconciliation;

[Operation("fleet.repository_placements.reconcile", PlatformRole.Control)]
public sealed record ReconcileRepositoryPlacements : ITenantSystemOperation<bool>
{
    public Guid TenantId => Run.TenantId;
    public required FleetRepositoryRun Run { get; init; }
}

public sealed class ReconcileRepositoryPlacementsHandler(CorfedoDbContext db, FleetPolicy policy)
    : IOperationHandler<ReconcileRepositoryPlacements, bool>
{
    /// <summary>The reason of an unavailable repository whose serving build the pinned engine no longer reads.</summary>
    public const string ServingBuildUnsupported = "serving_build_unsupported";

    public async ValueTask<bool> Handle(ReconcileRepositoryPlacements request, CancellationToken ct)
    {
        var run = request.Run;
        var (nodeIds, assignmentLimited) = await CandidateNodesAsync(run, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '2s'", ct);
        var nodes = await FleetTransitions.LockNodesAsync(db, nodeIds, ct);
        await TenantAccessLock.AcquireSharedAsync(db, run.TenantId, ct);
        var repository = await RepositoryLock.AcquireAsync(db, run.TenantId, run.RepositoryId, ct);
        var servingPolicy = await ServingPolicyAuthority.LockAsync(db, run.PolicyRevision, ct);
        if (repository is null || servingPolicy is null) return false;
        var publication = await db.RepositoryPublications.SingleOrDefaultAsync(x => x.RepositoryId == run.RepositoryId, ct);
        var placements = await db.DesiredPlacements.Where(x => x.RepositoryId == run.RepositoryId && x.Kind == IndexArtifactKind.Shard).ToArrayAsync(ct);
        // A concurrent plan may add a node after capture. Requeue instead of taking an out-of-order lock.
        if (placements.Any(p => !nodeIds.Contains(p.NodeId))) return false;
        var buildIds = BuildIds(publication);
        var builds = await db.IndexBuilds.AsNoTracking().Where(x => x.RepositoryId == run.RepositoryId && buildIds.Contains(x.BuildId)).ToArrayAsync(ct);
        var artifacts = await db.IndexArtifacts.AsNoTracking().Where(x => x.RepositoryId == run.RepositoryId && buildIds.Contains(x.BuildId)).ToArrayAsync(ct);
        var manifests = await db.NodeManifests.Where(x => nodeIds.Contains(x.NodeId)).ToDictionaryAsync(x => x.NodeId, ct);
        var observations = await db.ObservedPlacements.AsNoTracking().Where(x => x.RepositoryId == run.RepositoryId).ToArrayAsync(ct);
        var usage = await NodeCapacity.ReservedAsync(db, nodeIds, run.RepositoryId, ct);
        var active = await BuildClaims.TenantActiveAsync(db, ct);
        await run.Hold.GuardAsync(db, ct);
        var now = await FleetDatabaseClock.ReadAsync(db, ct);
        var observed = await FleetObservationWindow.ReadAsync(db, policy, now, ct);
        var admitted = await EngineNodeFences.AdmittedNodes(db).Where(x => nodeIds.Contains(x.Node.NodeId)).Select(x => x.Node.NodeId).ToArrayAsync(ct);
        nodes = nodes.Where(n => admitted.Contains(n.NodeId)).ToArray();
        // A retained build the pinned engine no longer reads serves no read, so it retires before its retention ends.
        var retired = publication?.RetainedBuildId is not null && (RepositoryPlacementPlan.RetentionEnd(publication) <= now
            || repository.Lifecycle != RepositoryLifecycle.Active || !builds.Any(b => b.BuildId == publication.RetainedBuildId && AcceptedArtifacts.IsServable(b)));
        if (retired) { publication!.RetainedBuildId = null; publication.RetainUntil = null; }
        var retentionEnd = RepositoryPlacementPlan.RetentionEnd(publication);
        var plan = new RepositoryPlacementPlan(repository, active, publication, servingPolicy, policy, nodes, builds, artifacts, placements, usage,
            manifests.Values.ToArray(), observations, now, observed);
        var removed = placements.Except(plan.Desired).ToArray(); var added = plan.Desired.Except(placements).ToArray();
        var changedNodes = removed.Concat(added).Select(x => x.NodeId).Distinct().ToArray();
        foreach (var id in added.Select(p => p.NodeId).Distinct())
        {
            var wire = plan.Desired.Where(p => p.NodeId == id).Select(p => new SearchPlacement
            {
                Artifact = AcceptedArtifacts.Reference(artifacts.Single(a => a.BuildId == p.BuildId && a.Kind == p.Kind && a.Ordinal == p.Ordinal),
                    builds.Single(b => b.BuildId == p.BuildId)), AssignmentRevision = long.MaxValue
            }).ToArray();
            if (await NodeAssignments.FitsRepositoryAsync(db, nodes.Single(n => n.NodeId == id), run.RepositoryId, wire, ct)) continue;
            await FleetOutcomes.RepositoryAsync(db, run, ReconciliationOutcome.WaitingForCapacity, ct, error: "assignment_limit");
            await transaction.CommitAsync(ct); return false;
        }
        foreach (var id in changedNodes) manifests[id].Revision = checked(manifests[id].Revision + 1);
        foreach (var row in added) row.AssignmentRevision = manifests[row.NodeId].Revision;
        db.DesiredPlacements.RemoveRange(removed); db.DesiredPlacements.AddRange(added);
        var cutoff = now - policy.HeartbeatTimeout;
        int[] protocols = EngineCompatibility.SearchProtocolVersions, formats = EngineCompatibility.ArtifactFormats;
        var eligible = await EngineNodeFences.AdmittedNodes(db).Select(x => x.Node).Where(observed.HeardAfter(cutoff))
            .CountAsync(n => n.Role == EngineNodeRole.Search && n.State == EngineNodeState.Active && n.StoppedAt == null && protocols.Contains(n.ProtocolVersion) && formats.Contains(n.ArtifactFormat), ct);
        int Ready(Guid? build) => build is null ? 0 : nodes.Count(n => FleetTransitions.Ready(policy, [n], manifests.Values,
            artifacts.Where(a => a.BuildId == build).ToArray(), plan.Desired, observations, now, observed));
        var status = new FleetReplicaStatus { Desired = servingPolicy.ReplicaCount, Eligible = eligible,
            ServingReady = Ready(publication?.ServingBuildId), TargetReady = Ready(publication?.TargetBuildId) };
        var missing = plan.Wanted.FirstOrDefault(b => plan.Copies(b.BuildId) < servingPolicy.ReplicaCount);
        var preparing = publication is not null && publication.TargetBuildId != publication.ServingBuildId && plan.Wanted.Any(b => b.BuildId == publication.TargetBuildId);
        if (missing is not null)
        {
            var occupied = plan.Desired.Select(p => p.NodeId).Distinct().ToArray();
            var free = EngineNodeFences.AdmittedNodes(db).Select(x => x.Node).Where(observed.HeardAfter(cutoff))
                .Where(n => n.Role == EngineNodeRole.Search && n.State == EngineNodeState.Active && n.StoppedAt == null && protocols.Contains(n.ProtocolVersion) && formats.Contains(n.ArtifactFormat)
                && !occupied.Contains(n.NodeId));
            var missingShards = artifacts.Count(a => a.BuildId == missing.BuildId && a.Kind == IndexArtifactKind.Shard);
            // Diagnostic reads do not reserve nodes; the chosen-node locks and complete-plan commit remain admission authority.
            var unusedNode = await free.AnyAsync(ct);
            var allPlacements = db.AcrossTenants(db.DesiredPlacements);
            var shardRoom = unusedNode && await free.AnyAsync(n => allPlacements
                .Count(p => p.NodeId == n.NodeId && p.Kind == IndexArtifactKind.Shard && p.RepositoryId != repository.RepositoryId)
                    + missingShards <= n.MaximumAssignments, ct);
            status = status with { Reason = eligible == 0 ? PlacementWaitingReason.Nodes
                : eligible < servingPolicy.ReplicaCount ? PlacementWaitingReason.InsufficientServingReplicas
                : preparing && publication!.ServingBuildId is not null && eligible == 1 ? PlacementWaitingReason.RefreshRequiresTwoProcesses
                : preparing && retentionEnd > now ? PlacementWaitingReason.Retention
                : !unusedNode ? PlacementWaitingReason.Nodes : !shardRoom ? PlacementWaitingReason.Shards : PlacementWaitingReason.Bytes };
        }
        else if (preparing && retentionEnd > now)
            status = status with { Reason = PlacementWaitingReason.Retention };
        if (status.Reason == PlacementWaitingReason.Retention) status = status with { RetryAt = retentionEnd };
        // The explicit assignment_limit diagnostic covers the nodes' assignment counts; it is not a disk-space diagnosis.
        if (missing is not null && assignmentLimited && status.Reason is PlacementWaitingReason.Bytes or PlacementWaitingReason.Shards)
            status = status with { Reason = PlacementWaitingReason.None };
        var outcome = repository.Lifecycle != RepositoryLifecycle.Active ? ReconciliationOutcome.Deleted
            : !active || publication?.ServingBuildId is not null && status.ServingReady == 0 ? ReconciliationOutcome.Unavailable
            : plan.Wanted.Length == 0 ? ReconciliationOutcome.Pending
            : missing is not null || status.Reason != PlacementWaitingReason.None ? ReconciliationOutcome.WaitingForCapacity
            : observations.Any(o => o.State == ObservedPlacementState.Failed && plan.Desired.Any(p => p.NodeId == o.NodeId && p.BuildId == o.BuildId
                && p.AssignmentRevision == o.AssignmentRevision) && nodes.Any(n => n.NodeId == o.NodeId && n.Incarnation == o.NodeIncarnation)) ? ReconciliationOutcome.ArtifactLoadFailed
            : publication?.ServingBuildId == publication?.TargetBuildId && status.ServingReady >= servingPolicy.ReplicaCount ? ReconciliationOutcome.Converged : ReconciliationOutcome.Loading;
        if (changedNodes.Length > 0 || retired) await FleetTransitions.AdvanceRoutingAsync(db, run.TenantId, run.RepositoryId, ct);
        // A serving build the pinned engine no longer reads stays unavailable until the repository is rebuilt.
        var unsupported = outcome == ReconciliationOutcome.Unavailable && active && builds.SingleOrDefault(b => b.BuildId == publication?.ServingBuildId) is { } serving
            && !AcceptedArtifacts.IsServable(serving);
        await FleetOutcomes.RepositoryAsync(db, run, outcome, ct, status,
            unsupported ? ServingBuildUnsupported : missing is not null && assignmentLimited ? "assignment_limit" : null);
        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        return changedNodes.Length > 0 || retired;
    }

    private async Task<(string[] Nodes, bool AssignmentLimited)> CandidateNodesAsync(FleetRepositoryRun run, CancellationToken ct)
    {
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var placements = await db.DesiredPlacements.AsNoTracking().Where(x => x.RepositoryId == run.RepositoryId && x.Kind == IndexArtifactKind.Shard).ToArrayAsync(ct);
        var ids = placements.Select(x => x.NodeId).ToHashSet(StringComparer.Ordinal);
        var assignmentLimited = false;
        var repository = await db.Repositories.AsNoTracking().SingleOrDefaultAsync(x => x.RepositoryId == run.RepositoryId, ct);
        var publication = await db.RepositoryPublications.AsNoTracking().SingleOrDefaultAsync(x => x.RepositoryId == run.RepositoryId, ct);
        var servingPolicy = await db.ServingPolicies.AsNoTracking().SingleAsync(ct);
        if (repository is not null && servingPolicy.Revision == run.PolicyRevision)
        {
            var buildIds = BuildIds(publication);
            var builds = await db.IndexBuilds.AsNoTracking().Where(x => x.RepositoryId == run.RepositoryId && buildIds.Contains(x.BuildId)).ToArrayAsync(ct);
            var artifacts = await db.IndexArtifacts.AsNoTracking().Where(x => x.RepositoryId == run.RepositoryId && buildIds.Contains(x.BuildId)).ToArrayAsync(ct);
            var now = await FleetDatabaseClock.ReadAsync(db, ct); var cutoff = now - policy.HeartbeatTimeout;
            var observed = await FleetObservationWindow.ReadAsync(db, policy, now, ct);
            int[] protocols = EngineCompatibility.SearchProtocolVersions, formats = EngineCompatibility.ArtifactFormats;
            var active = await BuildClaims.TenantActiveAsync(db, ct);
            var nodes = (await EngineNodeFences.AdmittedNodes(db).Select(x => x.Node).AsNoTracking().Where(x => ids.Contains(x.NodeId)).ToArrayAsync(ct)).ToList();
            var usage = (await NodeCapacity.ReservedAsync(db, ids.ToArray(), run.RepositoryId, ct)).ToList();
            var manifests = await db.NodeManifests.AsNoTracking().Where(x => ids.Contains(x.NodeId)).ToArrayAsync(ct);
            var observations = await db.ObservedPlacements.AsNoTracking().Where(x => x.RepositoryId == run.RepositoryId).ToArrayAsync(ct);
            RepositoryPlacementPlan Plan() => new(repository, active, publication, servingPolicy, policy, nodes.ToArray(), builds, artifacts, placements, usage.ToArray(),
                manifests, observations, now, observed);
            var plan = Plan();
            foreach (var id in plan.Desired.Except(placements).Select(p => p.NodeId).Distinct().ToArray())
            {
                var wire = plan.Desired.Where(p => p.NodeId == id).Select(p => new SearchPlacement
                {
                    Artifact = AcceptedArtifacts.Reference(artifacts.Single(a => a.BuildId == p.BuildId && a.Kind == p.Kind && a.Ordinal == p.Ordinal),
                        builds.Single(b => b.BuildId == p.BuildId)), AssignmentRevision = long.MaxValue
                }).ToArray();
                if (!await NodeAssignments.FitsRepositoryAsync(db, nodes.Single(n => n.NodeId == id), run.RepositoryId, wire, ct))
                { nodes.RemoveAll(n => n.NodeId == id); assignmentLimited = true; }
            }
            plan = Plan();
            // Demand is frozen above; each candidate page has its own short read view. Selected nodes are rechecked at commit.
            await snapshot.CommitAsync(ct);
            await snapshot.DisposeAsync();
            var reservations = from p in db.AcrossTenants(db.DesiredPlacements)
                               join a in db.AcrossTenants(db.IndexArtifacts)
                                 on new { p.BuildId, p.Kind, p.Ordinal } equals new { a.BuildId, a.Kind, a.Ordinal }
                               where p.Kind == IndexArtifactKind.Shard && p.RepositoryId != run.RepositoryId
                               select new { p.NodeId, p.TenantId, a.SizeBytes, a.ResidentBytes };
            foreach (var build in plan.Wanted)
            {
                var shards = artifacts.Where(a => a.BuildId == build.BuildId && a.Kind == IndexArtifactKind.Shard).ToArray();
                var demand = NodeCapacity.Shards(shards); decimal bytes = demand.DiskBytes, memory = demand.ResidentBytes; var count = shards.Length;
                var built = artifacts.Where(a => a.BuildId == build.BuildId).ToArray();
                var readable = built.Select(a => (long)a.FormatVersion).Distinct().ToArray();
                var backends = built.Select(a => a.StorageBackend).Distinct().ToArray(); var largest = built.Max(a => a.SizeBytes);
                var wire = shards.Select(a => new SearchPlacement { Artifact = AcceptedArtifacts.Reference(a, build), AssignmentRevision = long.MaxValue }).ToArray();
                for (var copy = plan.Copies(build.BuildId); copy < servingPolicy.ReplicaCount; copy++)
                {
                    var excluded = ids.ToArray(); var zones = plan.Zones(build.BuildId, nodes.ToArray());
                    var offset = 0;
                    var selected = false;
                    while (!selected)
                    {
                        ct.ThrowIfCancellationRequested();
                        await using var page = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
                        var candidates = await EngineNodeFences.AdmittedNodes(db).Select(x => x.Node).AsNoTracking().Where(observed.HeardAfter(cutoff))
                            .Where(n => n.Role == EngineNodeRole.Search && n.State == EngineNodeState.Active && n.StoppedAt == null && protocols.Contains(n.ProtocolVersion) && formats.Contains(n.ArtifactFormat)
                                && readable.All(f => n.SupportedArtifactFormats.Contains(f)) && backends.All(b => n.StorageBackends.Contains(b))
                                && n.MaximumArtifactBytes >= largest && !excluded.Contains(n.NodeId))
                            .Select(n => new { Node = n, Shards = reservations.Count(p => p.NodeId == n.NodeId),
                                Bytes = reservations.Where(p => p.NodeId == n.NodeId).Sum(p => (decimal?)p.SizeBytes) ?? 0,
                                Memory = (reservations.Where(p => p.NodeId == n.NodeId).Sum(p => (decimal?)p.ResidentBytes) ?? 0)
                                    + reservations.Where(p => p.NodeId == n.NodeId).Select(p => p.TenantId).Distinct().Count() * (decimal)EngineLimits.ModuleIndexBaseBytes })
                            // The plan adds the load and rebuild envelopes and this repository's tenant's base slack; this preselection does not.
                            .Where(n => n.Shards + count <= n.Node.MaximumAssignments && n.Bytes + bytes <= n.Node.MaximumDiskBytes
                                && n.Memory + memory <= n.Node.ManagedMemoryBytes)
                            .Select(n => new { n.Node,
                                ZoneRank = n.Node.Zone != null && n.Node.Zone != "" && !zones.Contains(n.Node.Zone) ? 0 : 1,
                                Load = Math.Max(Math.Max((n.Bytes + bytes) / n.Node.MaximumDiskBytes, (n.Memory + memory) / n.Node.ManagedMemoryBytes),
                                    (n.Shards + count) / (decimal)n.Node.MaximumAssignments) })
                            .OrderBy(n => n.ZoneRank).ThenBy(n => n.Load).ThenBy(n => EF.Functions.Collate(n.Node.NodeId, "C"))
                            .Skip(offset).Take(100).ToArrayAsync(ct);
                        var held = (await NodeCapacity.ReservedAsync(db, candidates.Select(x => x.Node.NodeId).ToArray(), run.RepositoryId, ct))
                            .ToDictionary(x => x.NodeId);
                        foreach (var candidate in candidates)
                        {
                            var reserved = held.GetValueOrDefault(candidate.Node.NodeId) ?? new() { NodeId = candidate.Node.NodeId };
                            if (!NodeCapacity.Fits(candidate.Node, reserved + demand)) continue;
                            if (!await NodeAssignments.FitsRepositoryAsync(db, candidate.Node, run.RepositoryId, wire, ct)) { assignmentLimited = true; continue; }
                            ids.Add(candidate.Node.NodeId); nodes.Add(candidate.Node);
                            usage.Add(reserved);
                            plan = Plan(); selected = true; break;
                        }
                        await page.CommitAsync(ct);
                        if (candidates.Length < 100) break;
                        offset = checked(offset + candidates.Length);
                    }
                    if (!selected) break;
                }
            }
            // Capacity can be evaluated on an unused candidate without making it a mutation lock.
            ids = placements.Select(p => p.NodeId).Concat(plan.Desired.Select(p => p.NodeId)).ToHashSet(StringComparer.Ordinal);
        }
        return (ids.Order(StringComparer.Ordinal).ToArray(), assignmentLimited);
    }

    private static Guid[] BuildIds(RepositoryPublication? p) => p is null ? []
        : new Guid?[] { p.TargetBuildId, p.ServingBuildId, p.RetainedBuildId }.OfType<Guid>().Distinct().ToArray();
}
