using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.Engine;

namespace Corfedo.Testing.Application.Search;

public static class ExecutionRoutes
{
    public static EngineReadNode Node(string id) => new() { NodeId = id, Incarnation = Guid.NewGuid(), AuthorityRevision = 1,
        RevokedBefore = null, Endpoint = "https://search.example" };
    public static RepositoryReadRoute Route(long id, EngineReadNode[] nodes, int partitions = 1)
    {
        var shards = Enumerable.Range(0, partitions).Select(i => new ShardReadPin { ArtifactId = Guid.NewGuid(), Attempt = 1,
            Commit = new('a', 40), Ordinal = i, PartitionCount = partitions, AssignmentRevision = 1 }).ToArray();
        return new() { RepositoryId = id, BuildId = Guid.NewGuid(), Shards = shards, Node = nodes.FirstOrDefault(),
            IndexingEnabled = true, Replicas = nodes.Select(node => new RepositoryReadReplica { Node = node, Shards = shards }).ToArray() };
    }
    public static PreparedCodeRead Snapshot(params RepositoryReadRoute[] routes) => new()
    {
        ContinuityId = Guid.NewGuid(),
        Authority = new() { TenantId = Guid.NewGuid(), ActorId = Guid.NewGuid(),
            TenantAccessRevision = 1, ActorSecurityRevision = 1 }, RoutingRevision = 1, Repositories = routes
    };
}
