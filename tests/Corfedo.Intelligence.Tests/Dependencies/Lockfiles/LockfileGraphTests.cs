using Evidence = Corfedo.Data.Entities.Intelligence;
using Corfedo.Intelligence.Dependencies.Lockfiles;
using Corfedo.Intelligence.Dependencies;

namespace Corfedo.Intelligence.Tests.Dependencies.Lockfiles;

[Trait("Category", "Unit")]
public sealed class LockfileGraphTests
{
    // 0 A and 1 C are direct in one framework each; 2 B is in both and requires 3 D only on net8.0.
    //   netstandard2.0: A → B        net8.0: C → B → D
    private static LockfileGraph Frameworks() => Graph(
        [(0, ["netstandard2.0"]), (1, ["net8.0"]), (2, ["net8.0", "netstandard2.0"]), (3, ["net8.0"])],
        [(null, 0, "netstandard2.0"), (null, 1, "net8.0"), (0, 2, "netstandard2.0"), (1, 2, "net8.0"), (2, 3, "net8.0")]);

    [Fact]
    public void A_chain_never_follows_edges_of_two_contexts()
    {
        var graph = Frameworks();
        var (chains, count) = graph.Shortest([[.. graph.Roots]], new HashSet<int> { 3 }, 3);
        var chain = Assert.Single(chains);
        Assert.Equal([1, 2, 3], chain.Steps);
        Assert.Equal(["net8.0"], graph.Names(chain.Contexts));
        Assert.Equal(1, count);
        Assert.Equal([1, 2, 3], graph.ShortestTree([[.. graph.Roots]])[3].Chain().Append(3));
    }

    [Fact]
    public void A_level_lists_the_requirements_of_its_path_context()
    {
        var graph = Frameworks();
        Assert.Empty(graph.Children(2, graph.Along([0, 2])));
        Assert.Equal([3], graph.Children(2, graph.Along([1, 2])));
        Assert.Empty(graph.AffectedBelow(2, graph.Along([0, 2]), new HashSet<int> { 3 }));
        Assert.Equal([0, 1, 2, 3], graph.Reach(graph.Roots).Order());
    }

    [Fact]
    public void Only_instances_above_through_one_context_count_an_affected_instance_below()
    {
        var below = Frameworks().Below([3]);
        Assert.Equal([1, 2], below.Keys.Order());
    }

    [Fact]
    public void A_chain_that_holds_in_several_contexts_is_one_chain()
    {
        var graph = Graph([(0, ["net8.0", "net9.0"]), (1, ["net8.0", "net9.0"])],
            [(null, 0, "net8.0"), (null, 0, "net9.0"), (0, 1, "net8.0"), (0, 1, "net9.0")]);
        var (chains, count) = graph.Shortest([[.. graph.Roots]], new HashSet<int> { 1 }, 3);
        Assert.Equal(1, count);
        Assert.Equal(["net8.0", "net9.0"], graph.Names(Assert.Single(chains).Contexts));
    }

    // A NuGet runtime section refines its framework section: 0 P is direct on net8.0 and requires 1 ILAsm there; only the
    // net8.0/linux-x64 section links ILAsm to 2 runtime.linux-x64.ILAsm. 3 Q is direct on net9.0 and also requires ILAsm.
    private static LockfileGraph Runtimes() => Graph(
        [(0, ["net8.0"]), (1, ["net8.0", "net8.0/linux-x64", "net9.0"]), (2, ["net8.0/linux-x64"]), (3, ["net9.0"])],
        [(null, 0, "net8.0"), (0, 1, "net8.0"), (1, 2, "net8.0/linux-x64"), (null, 3, "net9.0"), (3, 1, "net9.0")],
        ("net8.0/linux-x64", "net8.0"));

    [Fact]
    public void A_chain_in_a_framework_continues_into_its_runtime_section_and_stays_there()
    {
        var graph = Runtimes();
        var (chains, count) = graph.Shortest([[.. graph.Roots]], new HashSet<int> { 2 }, 3);
        var chain = Assert.Single(chains);
        Assert.Equal([0, 1, 2], chain.Steps);
        Assert.Equal(["net8.0/linux-x64"], graph.Names(chain.Contexts));
        Assert.Equal(1, count);
        Assert.Equal([0, 1, 2, 3], graph.Reach(graph.Roots).Order());
    }

    [Fact]
    public void A_runtime_section_adds_edges_only_to_its_own_framework()
    {
        var graph = Runtimes();
        Assert.Equal([2], graph.Children(1, graph.Along([0, 1])));
        Assert.Empty(graph.Children(1, graph.Along([3, 1])));
        // A chain in the framework holds in its runtime section too; its names leave the runtime section out.
        Assert.Equal(["net8.0"], graph.Names(graph.Along([0, 1])));
    }

    [Fact]
    public void A_lockfile_without_contexts_walks_every_edge()
    {
        var graph = Graph([(0, []), (1, []), (2, [])], [(null, 0, null), (0, 1, null), (1, 2, null), (null, 1, null)]);
        var (chains, count) = graph.Shortest([[.. graph.Roots]], new HashSet<int> { 2 }, 3);
        Assert.Equal([1, 2], Assert.Single(chains).Steps);
        Assert.Equal(1, count);
        Assert.Empty(graph.Names(chains[0].Contexts));
        Assert.Equal([1], graph.Children(0, graph.Along([0])));
    }

    [Fact]
    public void Chains_as_long_as_the_lockfile_are_found_without_recursion()
    {
        const int Length = 200_000;
        var graph = Graph([.. Enumerable.Range(0, Length).Select(x => (x, Array.Empty<string>()))],
            [(null, 0, null), .. Enumerable.Range(1, Length - 1).Select(x => ((int?)(x - 1), x, (string?)null))]);
        var (chains, count) = graph.Shortest([[.. graph.Roots]], new HashSet<int> { Length - 1 }, 3);
        Assert.Equal(Length, Assert.Single(chains).Steps.Length);
        Assert.Equal(1, count);
        var step = graph.ShortestTree([[.. graph.Roots]])[Length - 1];
        Assert.Equal(Length - 1, step.Depth);
        Assert.Equal(Length - 2, step.Chain()[^1]);
    }

    // Contexts are numbered in name order; a refinement names a context and the context it refines.
    private static LockfileGraph Graph((int Ordinal, string[] Contexts)[] packages, (int? From, int To, string? Context)[] edges,
        (string Context, string Refines)? refinement = null)
    {
        string[] names = [.. packages.SelectMany(x => x.Contexts).Concat(edges.Select(x => x.Context).OfType<string>()).Distinct().Order(StringComparer.Ordinal)];
        int Ordinal(string name) => Array.IndexOf(names, name);
        var contexts = new FileContexts(names.Select((x, i) => new Evidence.DependencyContext
        {
            ContextOrdinal = i, Name = x, RefinesContextOrdinal = refinement is { } r && r.Context == x ? Ordinal(r.Refines) : null
        }));
        return LockfileGraph.Of(new Evidence.DependencyFile { FileOrdinal = 0, Path = "packages.lock.json", Format = "nuget-lock" }, contexts,
            packages.Select(x => new Evidence.DependencyPackage
            {
                PackageOrdinal = x.Ordinal, Name = $"p{x.Ordinal}", ContextOrdinals = [.. x.Contexts.Select(Ordinal).Order()], IsDirect = false
            }),
            edges.Select((x, i) => new LockfileEdge { From = x.From, To = x.To, Requirement = i, Context = x.Context is { } c ? Ordinal(c) : null }));
    }
}

[Trait("Category", "Unit")]
public sealed class PackageDirectnessTests
{
    private static Evidence.DependencyPackage Package(int file, int ordinal, bool? isDirect) =>
        new() { FileOrdinal = file, PackageOrdinal = ordinal, Name = $"p{ordinal}", IsDirect = isDirect };

    private static Evidence.DependencyRequirement Edge(int file, int ordinal, int? from, int to) =>
        new() { FileOrdinal = file, RequirementOrdinal = ordinal, FromPackageOrdinal = from, ResolvedPackageOrdinal = to, Name = $"p{to}" };

    // Lockfile 0 states only true (mix.lock): 0 is direct, 1 is reached through it, 2 is reached from nothing. Lockfile 1 states
    // false without links (Pipfile.lock): 3 is direct, 4 is stated not direct. Lockfile 2 has a resolved root requirement to 5 and
    // a package 6 nothing states; 7 is reached from 5 although it states nothing.
    [Fact]
    public void Directness_is_a_root_then_stated_not_direct_or_reached_then_unknown()
    {
        Evidence.DependencyFile[] files = [.. Enumerable.Range(0, 3).Select(i => new Evidence.DependencyFile
            { FileOrdinal = i, Path = $"l{i}", Kind = Evidence.DependencyFileKind.Lockfile })];
        Evidence.DependencyPackage[] packages =
        [
            Package(0, 0, true), Package(0, 1, null), Package(0, 2, null),
            Package(1, 3, true), Package(1, 4, false),
            Package(2, 5, null), Package(2, 6, null), Package(2, 7, null)
        ];
        Evidence.DependencyRequirement[] requirements = [Edge(0, 0, 0, 1), Edge(2, 1, null, 5), Edge(2, 2, 5, 7)];
        var directness = LockfileRoots.Directness(files, [], packages, requirements);
        Assert.Equal(
        [
            Evidence.DependencyDirectness.Direct, Evidence.DependencyDirectness.Transitive, Evidence.DependencyDirectness.Unknown,
            Evidence.DependencyDirectness.Direct, Evidence.DependencyDirectness.Transitive,
            Evidence.DependencyDirectness.Direct, Evidence.DependencyDirectness.Unknown, Evidence.DependencyDirectness.Transitive
        ], Enumerable.Range(0, 8).Select(i => directness[i]));
    }
}
