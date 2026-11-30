using Corfedo.Contracts.Execution;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Engine;
using Corfedo.Features.Search.Engine;
using Corfedo.Features.Search.Reads;

namespace Corfedo.Features.Search.Execution;

public sealed record SearchExecutionPlan
{
    public required SearchStrategy Strategy { get; init; }
    public required IReadOnlyList<SearchGroupWork> Work { get; init; }
    public IReadOnlyList<SearchExecutionGroup> Groups => Work.Select(x => x.Group).ToArray();
    // The repositories without a build or without a node serving it; they have no group.
    public required IReadOnlyList<long> UnavailableRepositories { get; init; }

    // Records every group's engine attempts; used only when the caller asked for diagnostics and may see them.
    public SearchExecutionPlan WithDiagnostics() => this with { Work = [.. Work.Select(x => x with { Diagnostics = true })] };
}

/// <summary>One group's planned work: the nodes frozen at planning that may execute it and the strategy's prepared request.</summary>
public sealed record SearchGroupWork
{
    public required SearchExecutionGroup Group { get; init; }
    public required IReadOnlySet<string> Nodes { get; init; }
    public required PreparedSearchRequest Request { get; init; }
    // Records the group's engine attempts.
    public bool Diagnostics { get; init; }

    // The planned nodes the current read still qualifies for the group's exact pins.
    public IReadOnlyList<EngineReadNode> Replicas(PreparedCodeRead current) =>
        Array.AsReadOnly(Group.EligibleReplicas(current).Where(x => Nodes.Contains(x.NodeId)).ToArray());
}

/// <summary>One repository build of an execution group.</summary>
public sealed record GroupBuild
{
    public required long RepositoryId { get; init; }
    public required Guid BuildId { get; init; }
    // The build's full commit SHA.
    public required string Revision { get; init; }
}

/// <summary>A logical group freezes whole builds. Its executor may change only to a replica covering every identical pin.</summary>
public sealed class SearchExecutionGroup
{
    private readonly Dictionary<ulong, BuildPin> _pins;
    private readonly BuildPins _all;
    private readonly Dictionary<long, IReadOnlyList<ShardReadPin>> _shards;
    private readonly Dictionary<ulong, string> _revisions;
    public Guid Id { get; }
    public Guid TenantId { get; }
    public IReadOnlyList<GroupBuild> Builds { get; }

    internal SearchExecutionGroup(Guid tenant, IReadOnlyList<RepositoryReadRoute> routes, Guid? id = null)
    {
        TenantId = tenant;
        Id = id ?? Guid.NewGuid();
        Builds = Array.AsReadOnly(routes.Select(x => new GroupBuild { RepositoryId = x.RepositoryId, BuildId = x.BuildId!.Value, Revision = x.Revision! }).ToArray());
        _pins = routes.ToDictionary(x => (ulong)x.RepositoryId, x => Pin(x.RepositoryId, x.BuildId!.Value, x.Shards[0].Attempt));
        _all = EngineBuildPins.Create(_pins.Select(x => (x.Key, x.Value.Build)));
        _shards = routes.ToDictionary(x => x.RepositoryId, x => x.Shards);
        _revisions = Builds.ToDictionary(x => (ulong)x.RepositoryId, x => x.Revision);
    }

    internal bool Contains(FilePosition? file) => file is not null && file.RepositoryId <= long.MaxValue && _shards.TryGetValue(checked((long)file.RepositoryId), out var shards)
        && file.Partition < shards.Count;
    internal BuildPin Build(ulong repository) => _pins[repository].Clone();
    internal ReadScope Scope() => new() { TenantId = EngineGuid.ToBytes(TenantId), RepositoryIds = { Builds.Select(x => (ulong)x.RepositoryId) } };
    // The pins of every build, in the order of Builds and Scope().
    internal BuildPins Pins() => _all.Clone();
    internal BuildPins Pins(IEnumerable<ulong> repositories) => EngineBuildPins.Create(repositories.Select(x => (x, _pins[x].Build)));
    internal string Revision(ulong repository) => _revisions[repository];

    // Every original pin needs fresh qualification; failover preserves the group's exact build pins.
    public IReadOnlyList<EngineReadNode> EligibleReplicas(PreparedCodeRead current)
    {
        if (current.Authority.TenantId != TenantId) return [];
        var routes = current.Repositories.ToDictionary(x => x.RepositoryId);
        Dictionary<string, EngineReadNode>? common = null;
        foreach (var build in Builds)
        {
            if (!routes.TryGetValue(build.RepositoryId, out var route) || route.BuildId != build.BuildId) return [];
            var shards = _shards[build.RepositoryId];
            var replicas = route.Replicas.Where(replica => SearchExecutionGroups.SamePins(shards, replica.Shards))
                .ToDictionary(x => x.Node.NodeId, x => x.Node, StringComparer.Ordinal);
            if (common is null) common = replicas;
            else foreach (var id in common.Keys.ToArray())
                if (!replicas.TryGetValue(id, out var node) || node != common[id]) common.Remove(id);
            if (common.Count == 0) return [];
        }
        return Array.AsReadOnly(common!.Values.ToArray());
    }

    internal static BuildPin Pin(long repository, Guid build, int attempt) => new()
    {
        RepositoryId = (ulong)repository,
        Build = new() { BuildId = EngineGuid.ToBytes(build), Attempt = (uint)attempt }
    };
}

public static class SearchExecutionGroups
{
    // The strategy decides once, from the captured read, what each group sends.
    public static SearchExecutionPlan Create(PreparedCodeRead snapshot, ReplicaSelector selector, ReadBudget budget, SearchStrategy strategy)
    {
        var (groups, unavailable) = Partition(snapshot, selector, budget);
        var work = groups.Select(group => new SearchGroupWork
        {
            Group = group, Request = strategy.Prepare(group, snapshot),
            Nodes = group.EligibleReplicas(snapshot).Select(x => x.NodeId).ToHashSet(StringComparer.Ordinal)
        }).ToArray();
        return new() { Strategy = strategy, Work = Array.AsReadOnly(work), UnavailableRepositories = unavailable };
    }

    // Groups for reads that do not run through a strategy, over every replica with the pinned shards.
    internal static IReadOnlyList<SearchExecutionGroup> Groups(PreparedCodeRead snapshot, ReplicaSelector selector, ReadBudget budget) =>
        Partition(snapshot, selector, budget).Groups;

    private static (IReadOnlyList<SearchExecutionGroup> Groups, IReadOnlyList<long> Unavailable) Partition(PreparedCodeRead snapshot,
        ReplicaSelector selector, ReadBudget budget)
    {
        budget.Check();
        ReadScopeValidation.Repositories(snapshot.Repositories.Select(x => x.RepositoryId).ToArray());
        var pending = new Dictionary<long, Member>();
        var nodes = new Dictionary<string, Coverage>(StringComparer.Ordinal);
        var unavailable = new List<long>();
        foreach (var route in snapshot.Repositories)
        {
            budget.Check();
            var eligible = route.BuildId is null || route.Shards.Count == 0 ? [] : route.Replicas
                .Where(x => SamePins(route.Shards, x.Shards) && selector.Load(x.Node) is not null).ToArray();
            if (eligible.Length == 0)
            {
                unavailable.Add(route.RepositoryId);
                continue;
            }
            var member = new Member { Route = route };
            foreach (var replica in eligible)
            {
                if (!nodes.TryGetValue(replica.Node.NodeId, out var node))
                    nodes.Add(replica.Node.NodeId, node = new() { Node = replica.Node, Load = selector.Load(replica.Node) ?? int.MaxValue });
                if (node.Node != replica.Node) throw new OperationFailure(FailureCode.Unavailable, "A search snapshot contains inconsistent node authority.");
                node.Repositories.Add(route.RepositoryId);
                member.Nodes.Add(node);
            }
            pending.Add(route.RepositoryId, member);
        }

        // At most one initial entry per node and one update per affected node/build. Stale coverage entries are discarded, keeping greedy
        // work bounded.
        var choices = new PriorityQueue<(Coverage Node, int Count), (int Coverage, int Load, long Tie)>();
        foreach (var node in nodes.Values) Enqueue(node);
        var groups = new List<SearchExecutionGroup>();
        while (pending.Count != 0)
        {
            budget.Check();
            var choice = choices.Dequeue();
            var node = choice.Node;
            if (choice.Count != node.Repositories.Count || choice.Count == 0) continue;
            var routes = node.Repositories.Select(id => pending[id].Route).ToArray();
            groups.Add(new(snapshot.Authority.TenantId, routes));
            var affected = new HashSet<Coverage>();
            foreach (var route in routes)
            {
                var member = pending[route.RepositoryId];
                pending.Remove(route.RepositoryId);
                foreach (var covered in member.Nodes)
                {
                    covered.Repositories.Remove(route.RepositoryId);
                    affected.Add(covered);
                }
            }
            foreach (var covered in affected) if (covered.Repositories.Count != 0) Enqueue(covered);
        }
        return (Array.AsReadOnly(groups.ToArray()), Array.AsReadOnly(unavailable.Order().ToArray()));

        void Enqueue(Coverage node) => choices.Enqueue((node, node.Repositories.Count), (-node.Repositories.Count, node.Load, Random.Shared.NextInt64()));
    }

    internal static bool SamePins(IReadOnlyList<ShardReadPin> expected, IReadOnlyList<ShardReadPin> candidate) => expected.Count == candidate.Count
        && expected.Zip(candidate).All(pair => pair.First.ArtifactId == pair.Second.ArtifactId && pair.First.Attempt == pair.Second.Attempt
            && pair.First.Commit == pair.Second.Commit && pair.First.Ordinal == pair.Second.Ordinal && pair.First.PartitionCount == pair.Second.PartitionCount);
    private sealed class Member
    {
        public required RepositoryReadRoute Route { get; init; }
        public List<Coverage> Nodes { get; } = [];
    }
    private sealed class Coverage
    {
        public required EngineReadNode Node { get; init; }
        public required int Load { get; init; }
        public SortedSet<long> Repositories { get; } = [];
    }
}
