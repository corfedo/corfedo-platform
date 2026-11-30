using Corfedo.Features.Search.Engine;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Reads;

namespace Corfedo.Features.Tests.Search;

internal static class SearchGroups
{
    // Synthetic repositories with copies of the served repository's pins and replicas, grouped as given; real enrolled endpoint
    // credentials come from the shared PostgreSQL fixture. Each repository is named repo-<ID>. The replicas of an unconnected
    // repository are nodes the Gateway has no connection for.
    internal static (PreparedCodeRead Snapshot, IReadOnlyList<SearchExecutionGroup> Groups) Groups(PreparedCodeRead real, long[][] grouping,
        ReplicaSelector selector, ReadBudget budget, long[]? unconnected = null)
    {
        var source = real.Repositories[0]; var named = real.Selection!.View.Included[0];
        var routes = grouping.SelectMany(x => x).Select(id =>
        {
            var shards = source.Shards.Select(x => x with { ArtifactId = Guid.NewGuid() }).ToArray();
            var replicas = source.Replicas.Select(x => x with { Shards = shards, Node = unconnected?.Contains(id) == true
                ? x.Node with { NodeId = "unconnected-" + x.Node.NodeId, Incarnation = Guid.Empty } : x.Node }).ToArray();
            return source with { RepositoryId = id, BuildId = Guid.NewGuid(), Shards = shards, Replicas = replicas };
        }).ToArray();
        var snapshot = real with { Repositories = routes, Selection = real.Selection with { View = real.Selection.View with
            { Included = [.. routes.Select(x => named with { RepositoryId = x.RepositoryId, Name = "repo-" + x.RepositoryId })] } } };
        var groups = grouping.Select(ids => Assert.Single(SearchExecutionGroups.Groups(snapshot with
            { Repositories = [.. routes.Where(x => ids.Contains(x.RepositoryId))] }, selector, budget))).ToArray();
        return (snapshot, groups);
    }
}
