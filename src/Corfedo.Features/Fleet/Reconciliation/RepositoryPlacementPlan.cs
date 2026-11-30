using Corfedo.Contracts.Search;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Features.Engine;

namespace Corfedo.Features.Fleet.Reconciliation;

/// <summary>
/// Plans one repository from canonical inputs; desired artifacts are the only capacity reservations. Two kinds of complete copies stay
/// desired without being one of the build's <see cref="Copies"/>, so the planner keeps looking for a replacement: a copy on a draining
/// node, for as long as the node keeps its copies, and a copy on a node that lost its health, until the plan places the build on
/// another node. When a build has more copies than the replica count, the ready ones are kept first.
/// </summary>
internal sealed class RepositoryPlacementPlan
{
    public List<DesiredPlacement> Desired { get; } = [];
    public IndexBuild[] Wanted { get; }
    private readonly HashSet<(Guid BuildId, string NodeId)> _uncounted = [];

    public RepositoryPlacementPlan(Repository repository, bool tenantActive, RepositoryPublication? publication,
        ServingPolicyState servingPolicy, FleetPolicy timings, EngineNode[] nodes, IndexBuild[] builds,
        IndexArtifact[] artifacts, DesiredPlacement[] existing, NodeReservation[] usage, NodeManifestState[] manifests,
        ObservedPlacement[] observations, DateTimeOffset now, FleetObservationWindow observed)
    {
        var byKey = artifacts.ToDictionary(a => (a.BuildId, a.Kind, a.Ordinal));
        Wanted = builds.Where(b => repository.Lifecycle == RepositoryLifecycle.Active && tenantActive
                && AcceptedArtifacts.Complete(b, artifacts.Where(a => a.BuildId == b.BuildId).ToArray())
                && (b.BuildId == publication?.ServingBuildId || (b.BuildId == publication?.TargetBuildId
                    && repository.IndexingEnabled && b.Generation == repository.DesiredGeneration)))
            .OrderBy(b => b.BuildId == publication?.ServingBuildId ? 0 : 1).ToArray();

        // Retained copies are frozen demand: health loss cannot repair them or shorten the retirement promise.
        if (repository.Lifecycle == RepositoryLifecycle.Active && RetentionEnd(publication) > now)
            Desired.AddRange(existing.Where(p => p.BuildId == publication!.RetainedBuildId));
        foreach (var build in Wanted)
        {
            var accepted = artifacts.Where(x => x.BuildId == build.BuildId).ToArray();
            var shards = accepted.Where(x => x.Kind == IndexArtifactKind.Shard).ToArray();
            var demand = NodeCapacity.Shards(shards);
            bool Available(EngineNode node)
            {
                if (!EngineCompatibility.Loads(node, accepted) || Desired.Any(p => p.NodeId == node.NodeId && p.BuildId == build.BuildId)) return false;
                var reserved = Reserved(node) + demand;
                return NodeCapacity.Fits(node, reserved) && reserved.Shards <= node.MaximumAssignments;
            }
            // Desired copies of this repository, retained ones included, reserve beside the other repositories' placements.
            NodeReservation Reserved(EngineNode node) => (usage.SingleOrDefault(x => x.NodeId == node.NodeId) ?? new() { NodeId = node.NodeId })
                + NodeCapacity.Shards(Desired.Where(p => p.NodeId == node.NodeId).Select(p => byKey[(p.BuildId, p.Kind, p.Ordinal)]).ToArray());

            // Preserve complete healthy/grace-period copies before ranking any new capacity. A draining node's copy is preserved beside
            // the replica count. Ready copies come first, so copies beyond the replica count are dropped from those that are not ready.
            var lost = new List<(EngineNode Node, DesiredPlacement[] Copy)>();
            bool Ready(IGrouping<string, DesiredPlacement> copy) => nodes.SingleOrDefault(n => n.NodeId == copy.Key) is { } node
                && FleetTransitions.Ready(timings, [node], manifests, shards, copy, observations, now, observed);
            foreach (var copy in existing.Where(p => p.BuildId == build.BuildId).GroupBy(p => p.NodeId)
                .OrderByDescending(Ready).ThenBy(g => g.Key, StringComparer.Ordinal))
            {
                var node = nodes.SingleOrDefault(n => n.NodeId == copy.Key);
                if (node is null || copy.Count() != shards.Length || !shards.All(a => copy.Any(p => p.Kind == a.Kind && p.Ordinal == a.Ordinal))) continue;
                var draining = node.State == EngineNodeState.Draining;
                if (!draining && Copies(build.BuildId) >= servingPolicy.ReplicaCount) continue;
                if (timings.Retain(node, now, observed) && Available(node))
                {
                    Desired.AddRange(copy);
                    if (draining) _uncounted.Add((build.BuildId, node.NodeId));
                }
                else if (timings.HealthLost(node, now, observed)) lost.Add((node, copy.ToArray()));
            }
            while (Copies(build.BuildId) < servingPolicy.ReplicaCount)
            {
                var zones = Zones(build.BuildId, nodes);
                var node = nodes.Where(n => timings.Healthy(n, now, observed) && Available(n))
                    .OrderByDescending(n => !string.IsNullOrEmpty(n.Zone) && !zones.Contains(n.Zone))
                    .ThenBy(n => NodeCapacity.Load(n, Reserved(n) + demand))
                    .ThenBy(n => n.NodeId, StringComparer.Ordinal).FirstOrDefault();
                if (node is null) break;
                foreach (var shard in shards)
                    Desired.Add(new() { NodeId = node.NodeId, TenantId = build.TenantId, RepositoryId = build.RepositoryId,
                        BuildId = build.BuildId, Kind = shard.Kind, Ordinal = shard.Ordinal });
            }
            // Each copy the plan could not place holds one health-lost copy.
            var held = 0;
            foreach (var (node, copy) in lost)
            {
                if (Copies(build.BuildId) + held >= servingPolicy.ReplicaCount) break;
                if (!Available(node)) continue;
                Desired.AddRange(copy); _uncounted.Add((build.BuildId, node.NodeId)); held++;
            }
        }
    }

    // The Gateway resolves a retained build until RetainUntil. Its copies stay desired for the longest read deadline after
    // that, so reads admitted before RetainUntil complete.
    public static DateTimeOffset? RetentionEnd(RepositoryPublication? publication) =>
        publication?.RetainUntil?.AddMilliseconds(CodeReadLimits.MaximumDeadlineMilliseconds);

    public int Copies(Guid build) => Desired.Where(p => p.BuildId == build && !_uncounted.Contains((build, p.NodeId))).Select(p => p.NodeId).Distinct().Count();
    public string[] Zones(Guid build, EngineNode[] nodes) => nodes.Where(n => !string.IsNullOrEmpty(n.Zone) && !_uncounted.Contains((build, n.NodeId))
        && Desired.Any(p => p.NodeId == n.NodeId && p.BuildId == build)).Select(n => n.Zone!).Distinct(StringComparer.Ordinal).ToArray();
}
