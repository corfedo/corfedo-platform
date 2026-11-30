using Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Dependencies.Lockfiles;

/// <summary>A resolved requirement inside one lockfile; a root requirement has no requiring instance.</summary>
internal readonly record struct LockfileEdge
{
    public int? From { get; init; }
    public required int To { get; init; }
    public required int Requirement { get; init; }
    // The ordinal of the lockfile context the requirement is stated in; null when the format names none.
    public int? Context { get; init; }
}

/// <summary>
/// A set of one lockfile's contexts by their position in <see cref="FileContexts.All"/>. <c>null</c> stands for every
/// context: a lockfile without contexts, an edge stated in none, or a chain that has not yet followed a context's edge.
/// </summary>
internal sealed class ContextSet : IEquatable<ContextSet>
{
    private readonly ulong[] _words;

    private ContextSet(ulong[] words) => _words = words;

    public static ContextSet Of(IEnumerable<int> indexes, int count)
    {
        var words = new ulong[(count + 63) / 64];
        foreach (var i in indexes) words[i / 64] |= 1UL << (i % 64);
        return new(words);
    }

    /// <summary>The contexts in both; either side <c>null</c> leaves the other.</summary>
    public static ContextSet? Intersect(ContextSet? a, ContextSet? b)
    {
        if (a is null) return b;
        if (b is null) return a;
        var words = new ulong[a._words.Length];
        for (var i = 0; i < words.Length; i++) words[i] = a._words[i] & b._words[i];
        return new(words);
    }

    /// <summary>The contexts in either; either side <c>null</c> is every context.</summary>
    public static ContextSet? Union(ContextSet? a, ContextSet? b)
    {
        if (a is null || b is null) return null;
        var words = new ulong[a._words.Length];
        for (var i = 0; i < words.Length; i++) words[i] = a._words[i] | b._words[i];
        return new(words);
    }

    public bool IsEmpty => _words.All(x => x == 0);

    public IEnumerable<int> Indexes()
    {
        for (var i = 0; i < _words.Length * 64; i++)
            if ((_words[i / 64] & (1UL << (i % 64))) != 0) yield return i;
    }

    public bool Equals(ContextSet? other) => other is not null && _words.AsSpan().SequenceEqual(other._words);
    public override bool Equals(object? obj) => Equals(obj as ContextSet);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var word in _words) hash.Add(word);
        return hash.ToHashCode();
    }
}

/// <summary>
/// The last step of a shortest chain: its instance, the step before it (null at a top), the source whose top starts the
/// chain, the number of instances before it and the chain's contexts.
/// </summary>
internal sealed class ShortestStep(ShortestStep? previous, int instance, int source, int depth, ContextSet? contexts)
{
    public ShortestStep? Previous { get; } = previous;
    public int Instance { get; } = instance;
    public int Source { get; } = source;
    public int Depth { get; } = depth;
    public ContextSet? Contexts { get; } = contexts;

    /// <summary>The instances before this step, the top first.</summary>
    public int[] Chain()
    {
        var chain = new int[Depth];
        for (var at = Previous; at is not null; at = at.Previous) chain[at.Depth] = at.Instance;
        return chain;
    }
}

/// <summary>
/// One lockfile's instances and resolved requirements, read whole. Children and parents list each instance once, in
/// requirement order. A lockfile with contexts (NuGet target sections) states each requirement in one context; a chain
/// follows an edge only in a context every earlier edge and its top's root requirements share, so no chain mixes edges
/// of two contexts. An edge stated in a context also holds in the contexts that refine it (a NuGet framework and runtime
/// section over its framework section), so a chain in a framework continues into a runtime section's edges and stays in
/// that runtime section. Walks therefore visit (instance, context set) states; the context set of a chain is the
/// intersection along it, so one chain valid in several contexts is one chain.
/// </summary>
internal sealed class LockfileGraph
{
    public required DependencyFile File { get; init; }
    public required IReadOnlyDictionary<int, DependencyPackage> Packages { get; init; }
    /// <summary>The contexts of the lockfile; none without contexts.</summary>
    public FileContexts Contexts { get; private init; } = FileContexts.None;
    private readonly Dictionary<int, List<int>> _children = [];
    private readonly Dictionary<int, List<int>> _parents = [];
    // The contexts of the requirements from one instance to another; absent when one of them names none.
    private readonly Dictionary<(int From, int To), ContextSet> _edgeContexts = [];
    // The contexts of the root requirements to an instance; absent when one of them names none.
    private readonly Dictionary<int, ContextSet> _rootContexts = [];
    // Instances a resolved root requirement points to.
    public HashSet<int> RootTargets { get; } = [];

    public static LockfileGraph Of(DependencyFile file, FileContexts contexts, IEnumerable<DependencyPackage> packages, IEnumerable<LockfileEdge> edges)
    {
        var instances = packages.ToDictionary(x => x.PackageOrdinal);
        LockfileEdge[] ordered = [.. edges.OrderBy(x => x.Requirement)];
        // Sets are immutable, so each context's set, with the contexts refining it, is built once.
        var sets = new Dictionary<int, ContextSet>();
        ContextSet? Set(int? context) => context is not { } ordinal ? null
            : sets.TryGetValue(ordinal, out var set) ? set : sets[ordinal] = ContextSet.Of(contexts.WithRefining(ordinal), contexts.All.Count);
        var graph = new LockfileGraph { File = file, Packages = instances, Contexts = contexts };
        var rootsWithout = new HashSet<int>();
        var edgesWithout = new HashSet<(int, int)>();
        foreach (var edge in ordered)
        {
            if (!instances.ContainsKey(edge.To)) continue;
            if (edge.From is not { } from)
            {
                graph.RootTargets.Add(edge.To);
                Merge(graph._rootContexts, rootsWithout, edge.To, Set(edge.Context));
                continue;
            }
            if (!instances.ContainsKey(from)) continue;
            Add(graph._children, from, edge.To);
            Add(graph._parents, edge.To, from);
            Merge(graph._edgeContexts, edgesWithout, (from, edge.To), Set(edge.Context));
        }
        return graph;
    }

    // A key stated once without a context stands for every context.
    private static void Merge<TKey>(Dictionary<TKey, ContextSet> sets, HashSet<TKey> without, TKey key, ContextSet? set) where TKey : notnull
    {
        if (without.Contains(key)) return;
        if (set is null)
        {
            without.Add(key);
            sets.Remove(key);
            return;
        }
        sets[key] = sets.TryGetValue(key, out var known) ? ContextSet.Union(known, set)! : set;
    }

    private static void Add(Dictionary<int, List<int>> lists, int key, int value)
    {
        if (!lists.TryGetValue(key, out var list)) lists[key] = list = [];
        if (!list.Contains(value)) list.Add(value);
    }

    public IReadOnlyList<int> Children(int instance) => _children.TryGetValue(instance, out var list) ? list : [];
    public IReadOnlyList<int> Parents(int instance) => _parents.TryGetValue(instance, out var list) ? list : [];

    /// <summary>The lockfile's roots by <see cref="LockfileRoots"/>: targets of root requirements and instances it marks direct.</summary>
    public IEnumerable<int> Roots => Packages.Values.Where(x => LockfileRoots.IsRoot(x.IsDirect, RootTargets.Contains(x.PackageOrdinal))).Select(x => x.PackageOrdinal);

    /// <summary>The contexts a chain starting at the instance has: those of its root requirements, or every context.</summary>
    public ContextSet? Start(int instance) => _rootContexts.GetValueOrDefault(instance);

    /// <summary>The contexts a chain with <paramref name="contexts"/> keeps by following the edge; empty when it cannot follow it.</summary>
    public ContextSet? Step(ContextSet? contexts, int from, int to) => ContextSet.Intersect(contexts, _edgeContexts.GetValueOrDefault((from, to)));

    /// <summary>The contexts of a chain of instances from its first, or an empty set when the chain crosses contexts.</summary>
    public ContextSet? Along(IReadOnlyList<int> chain)
    {
        if (chain.Count == 0) return null;
        var contexts = Start(chain[0]);
        for (var i = 1; i < chain.Count && contexts?.IsEmpty != true; i++) contexts = Step(contexts, chain[i - 1], chain[i]);
        return contexts;
    }

    /// <summary>The children a chain with <paramref name="contexts"/> can follow, in requirement order.</summary>
    public IReadOnlyList<int> Children(int instance, ContextSet? contexts) =>
        contexts is null ? Children(instance) : [.. Children(instance).Where(x => Step(contexts, instance, x)?.IsEmpty != true)];

    /// <summary>The names of a context set by <see cref="FileContexts.Names"/>; empty for every context.</summary>
    public IReadOnlyList<string> Names(ContextSet? contexts) => contexts is null ? [] : Contexts.Names(contexts.Indexes());

    /// <summary>The instances reachable from the starts, the starts included.</summary>
    public HashSet<int> Reach(IEnumerable<int> starts)
    {
        var reached = new HashSet<int>();
        var seen = new HashSet<(int, ContextSet?)>();
        var stack = new Stack<(int Instance, ContextSet? Contexts)>(starts.Select(x => (x, Start(x))));
        while (stack.Count > 0)
        {
            var state = stack.Pop();
            if (!seen.Add(state)) continue;
            reached.Add(state.Instance);
            foreach (var child in Children(state.Instance))
                if (Step(state.Contexts, state.Instance, child) is var next && next?.IsEmpty != true) stack.Push((child, next));
        }
        return reached;
    }

    /// <summary>The affected instances a chain with <paramref name="contexts"/> reaches below the instance, the instance only through a
    /// cycle.</summary>
    public HashSet<int> AffectedBelow(int instance, ContextSet? contexts, IReadOnlySet<int> affected)
    {
        var found = new HashSet<int>();
        var seen = new HashSet<(int, ContextSet?)>();
        var stack = new Stack<(int Instance, ContextSet? Contexts)>();
        foreach (var child in Children(instance))
            if (Step(contexts, instance, child) is var next && next?.IsEmpty != true) stack.Push((child, next));
        while (stack.Count > 0)
        {
            var state = stack.Pop();
            if (!seen.Add(state)) continue;
            if (affected.Contains(state.Instance)) found.Add(state.Instance);
            foreach (var child in Children(state.Instance))
                if (Step(state.Contexts, state.Instance, child) is var next && next?.IsEmpty != true) stack.Push((child, next));
        }
        return found;
    }

    /// <summary>
    /// For each instance above an affected instance through a chain within one context, the distinct affected instances
    /// below it; an affected instance is below itself only through a cycle.
    /// </summary>
    public Dictionary<int, HashSet<int>> Below(IEnumerable<int> affected)
    {
        var below = new Dictionary<int, HashSet<int>>();
        foreach (var target in affected)
        {
            var seen = new HashSet<(int, ContextSet?)>();
            var stack = new Stack<(int Instance, ContextSet? Contexts)>();
            foreach (var parent in Parents(target))
                if (Step(null, parent, target) is var next && next?.IsEmpty != true) stack.Push((parent, next));
            while (stack.Count > 0)
            {
                var state = stack.Pop();
                if (!seen.Add(state)) continue;
                if (!below.TryGetValue(state.Instance, out var set)) below[state.Instance] = set = [];
                set.Add(target);
                foreach (var parent in Parents(state.Instance))
                    if (Step(state.Contexts, parent, state.Instance) is var next && next?.IsEmpty != true) stack.Push((parent, next));
            }
        }
        return below;
    }

    /// <summary>
    /// One shortest chain to every instance the sources' tops reach, as its last step. Tops and children are visited in
    /// source, then ordinal order.
    /// </summary>
    public Dictionary<int, ShortestStep> ShortestTree(IReadOnlyList<IReadOnlyCollection<int>> sources)
    {
        var tree = new Dictionary<int, ShortestStep>();
        var states = new HashSet<(int, ContextSet?)>();
        var queue = new Queue<ShortestStep>();
        void Visit(ShortestStep? previous, int instance, ContextSet? contexts, int source)
        {
            if (!states.Add((instance, contexts))) return;
            var step = new ShortestStep(previous, instance, source, previous is null ? 0 : previous.Depth + 1, contexts);
            tree.TryAdd(instance, step);
            queue.Enqueue(step);
        }
        for (var source = 0; source < sources.Count; source++)
            foreach (var top in sources[source].Order())
                if (Packages.ContainsKey(top)) Visit(null, top, Start(top), source);
        while (queue.Count > 0)
        {
            var step = queue.Dequeue();
            foreach (var child in Children(step.Instance).Order())
                if (Step(step.Contexts, step.Instance, child) is var next && next?.IsEmpty != true) Visit(step, child, next, step.Source);
        }
        return tree;
    }

    /// <summary>
    /// Up to <paramref name="limit"/> shortest chains to any of the targets from the tops of labelled sources (a chain
    /// starts at a top and ends at a target), with their contexts, in label, then ordinal order, and the number of shortest
    /// chains (saturating). Empty when no top reaches a target.
    /// </summary>
    public (List<(int Source, int[] Steps, ContextSet? Contexts)> Chains, long Count) Shortest(IReadOnlyList<IReadOnlyCollection<int>> sources,
        IReadOnlySet<int> targets, int limit)
    {
        // A chain's context set follows from its instances, so counting chains per state counts each chain once.
        var depth = new Dictionary<(int Instance, ContextSet? Contexts), int>();
        var count = new Dictionary<(int, ContextSet?), long>();
        var labels = new Dictionary<(int, ContextSet?), List<int>>();
        var predecessors = new Dictionary<(int, ContextSet?), List<(int, ContextSet?)>>();
        var queue = new Queue<(int Instance, ContextSet? Contexts)>();
        for (var source = 0; source < sources.Count; source++)
            foreach (var top in sources[source].Order())
            {
                if (!Packages.ContainsKey(top)) continue;
                var state = (top, Start(top));
                if (!labels.TryGetValue(state, out var list)) labels[state] = list = [];
                if (list.Contains(source)) continue;
                list.Add(source);
                count[state] = Saturating(count.GetValueOrDefault(state), 1);
                if (depth.TryAdd(state, 0)) queue.Enqueue(state);
            }
        int? found = null;
        while (queue.Count > 0)
        {
            var state = queue.Dequeue();
            if (found is { } f && depth[state] >= f) break;
            if (targets.Contains(state.Instance)) found ??= depth[state];
            foreach (var child in Children(state.Instance))
            {
                if (Step(state.Contexts, state.Instance, child) is var next && next?.IsEmpty == true) continue;
                var to = (child, next);
                if (depth.TryAdd(to, depth[state] + 1)) queue.Enqueue(to);
                else if (depth[to] != depth[state] + 1) continue;
                count[to] = Saturating(count.GetValueOrDefault(to), count[state]);
                if (!predecessors.TryGetValue(to, out var list)) predecessors[to] = list = [];
                list.Add(state);
            }
        }
        var ends = depth.Where(x => targets.Contains(x.Key.Instance)).ToArray();
        if (ends.Length == 0) return ([], 0);
        var shortest = ends.Min(x => x.Value);
        (int, ContextSet?)[] last = [.. ends.Where(x => x.Value == shortest).Select(x => x.Key).OrderBy(x => x.Instance)];
        // Depth first from each end through its predecessors in ordinal order, without recursion: a chain can be as
        // long as the lockfile. Every predecessor leads to a top, so the walk visits O(limit × depth) states.
        var chains = new List<(int, int[], ContextSet?)>();
        foreach (var end in last)
        {
            var path = new List<((int Instance, ContextSet? Contexts) State, (int, ContextSet?)[] Previous, int Next)>();
            void Enter((int Instance, ContextSet? Contexts) state)
            {
                path.Add((state, depth[state] > 0 ? [.. predecessors[state].OrderBy(x => x.Item1)] : [], 0));
                if (depth[state] > 0) return;
                int[] steps = [.. Enumerable.Range(0, path.Count).Select(i => path[path.Count - 1 - i].State.Instance)];
                foreach (var source in labels[state])
                    if (chains.Count < limit) chains.Add((source, steps, end.Item2));
            }
            Enter(end);
            while (path.Count > 0 && chains.Count < limit)
            {
                var (state, previous, next) = path[^1];
                if (next == previous.Length)
                {
                    path.RemoveAt(path.Count - 1);
                    continue;
                }
                path[^1] = (state, previous, next + 1);
                Enter(previous[next]);
            }
        }
        return ([.. chains.OrderBy(x => x.Item1)], last.Aggregate(0L, (sum, x) => Saturating(sum, count[x])));
    }

    private static long Saturating(long a, long b) => a > long.MaxValue - b ? long.MaxValue : a + b;
}
