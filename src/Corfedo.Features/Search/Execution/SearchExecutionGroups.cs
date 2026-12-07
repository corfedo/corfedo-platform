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
    // The rounds mode of the plan's work (SearchGroupWork.RoundsMode); false for a plan without work. Planning decides it once and
    // stamps the same value on every work item: true when the strategy ranks modules, the plan has a group and every replica eligible
    // for the read's groups serves the module ranking rounds. Every call and failover of the request keeps it. The mode alone does not
    // run the rounds (RunsRankingRounds).
    public bool RoundsMode => Work.Count > 0 && Work[0].RoundsMode;
    // Whether the search runs the module ranking rounds before its search round: a request in the rounds mode over several groups whose
    // strategy needs one module ranking across them. Otherwise it searches its groups in one wave.
    public bool RunsRankingRounds => RoundsMode && Work.Count > 1 && Strategy.NeedsModuleRanking;

    // Records every group's engine attempts; used only when the caller asked for diagnostics and may see them.
    public SearchExecutionPlan WithDiagnostics() => this with { Work = [.. Work.Select(x => x with { Diagnostics = true })] };
}

/// <summary>
/// One group's planned work: the nodes frozen at planning that may execute it and the strategy's prepared request. Planning constructs
/// it with the group, the request and the rounds mode, which stay fixed, and the group's replicas in the planned read; only whether it
/// records diagnostics can change.
/// </summary>
public sealed record SearchGroupWork
{
    // The read the plan was created from and the group's replicas in it, computed once at construction.
    private readonly (PreparedCodeRead Read, IReadOnlyList<EngineReadNode> Replicas) _planned;

    // The work of the group in the read the plan is created from, given the group's eligible replicas in that read: they are its nodes.
    internal SearchGroupWork(SearchExecutionGroup group, PreparedSearchRequest request, bool roundsMode, PreparedCodeRead read,
        IReadOnlyList<EngineReadNode> eligible)
    {
        Group = group;
        Request = request;
        RoundsMode = roundsMode;
        Nodes = eligible.Select(x => x.NodeId).ToHashSet(StringComparer.Ordinal);
        _planned = (read, Qualified(eligible));
    }

    public SearchExecutionGroup Group { get; }
    public IReadOnlySet<string> Nodes { get; }
    public PreparedSearchRequest Request { get; }
    // Records the group's engine attempts.
    public bool Diagnostics { get; init; }
    // The request's rounds mode, the same on every work item of the plan (SearchExecutionPlan.RoundsMode). In it the group's requests
    // are scoped to the group, and a replica that does not serve the rounds is not eligible, on the first attempt and on every refreshed
    // route, so no call of the request reaches a node that would ignore a supplied ranking.
    public bool RoundsMode { get; }
    // The prepared request of the module ranking rounds; only a request in the rounds mode has one.
    internal PreparedRankingRequest Ranking => RoundsMode && Request is PreparedRankingRequest ranking ? ranking
        : throw new InvalidOperationException("The group's request is not in the rounds mode.");

    // The planned nodes the current read still qualifies for the group's exact pins, in the request's rounds mode. For the very read the
    // plan was created from they are the replicas computed at planning, one list every call shares.
    public IReadOnlyList<EngineReadNode> Replicas(PreparedCodeRead current) => ReferenceEquals(current, _planned.Read) ? _planned.Replicas
        : Qualified(Group.EligibleReplicas(current));

    private IReadOnlyList<EngineReadNode> Qualified(IReadOnlyList<EngineReadNode> eligible) => Array.AsReadOnly(eligible
        .Where(x => Nodes.Contains(x.NodeId) && (!RoundsMode || x.ServesRankingRounds)).ToArray());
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
    // Whether the group pins the repository.
    internal bool Holds(ulong repository) => _pins.ContainsKey(repository);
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
        return Plan(groups, unavailable, snapshot, strategy);
    }

    // The plan over the partitioned groups of the read: the rounds mode, each group's work with its prepared request and its replicas in
    // the read, in the order of the groups.
    internal static SearchExecutionPlan Plan(IReadOnlyList<SearchExecutionGroup> groups, IReadOnlyList<long> unavailable, PreparedCodeRead read,
        SearchStrategy strategy)
    {
        var eligible = groups.Select(group => group.EligibleReplicas(read)).ToArray();
        // One rounds mode for the whole request, stamped on every work item; the plan reads it from its work. Suppressed replicas count:
        // a failover may still reach them. A plan without a group has no replica to serve the rounds.
        var rounds = strategy.RanksModules && eligible.Length > 0 && eligible.All(replicas => replicas.All(x => x.ServesRankingRounds));
        var work = groups.Select((group, i) => new SearchGroupWork(group, strategy.Prepare(group, read, rounds), rounds, read, eligible[i])).ToArray();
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
