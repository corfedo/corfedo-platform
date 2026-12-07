using static Corfedo.Testing.Application.Search.ExecutionRoutes;
using System.Buffers.Binary;
using System.Text;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Reads;
using Google.Protobuf;

namespace Corfedo.Features.Tests.Search.Execution;

[Trait("Category", "Unit")]
public sealed class ModuleRankingCutTests
{
    // A valid list keeps its keys in order, and the cut decodes each key into its repository and directory, the root module and a
    // directory beyond ASCII included; an empty list is valid.
    [Fact]
    public void Candidates_keep_their_keys_and_the_cut_decodes_their_modules()
    {
        var (first, _, _) = Groups();
        var keys = new[] { EngineOrderKeys.Modules(9, 2, "src/api"), EngineOrderKeys.Modules(4, 1, "."), EngineOrderKeys.Modules(4, 1, "zł") };
        var list = Valid(keys, first);
        Assert.Equal(keys, list);
        Assert.Equal([(2ul, "src/api", 0u), (1ul, ".", 1u), (1ul, "zł", 2u)], Modules(Assert.Single(ModuleRankingCut.Cut([list]))));
        Assert.Empty(ModuleRankingCut.Candidates(List([]), first.Group)!);
    }

    // A list that is too long, a key that is not a module key or has no or a malformed directory, keys that repeat or descend, and a
    // module outside the group's pinned repositories make the list invalid.
    [Theory]
    [InlineData("too-many")] [InlineData("projection")] [InlineData("short")] [InlineData("no-directory")] [InlineData("utf8")]
    [InlineData("repeated")] [InlineData("descending")] [InlineData("other-group")] [InlineData("unknown-repository")]
    public void Malformed_candidate_lists_are_rejected(string shape)
    {
        var (first, _, _) = Groups();
        var valid = EngineOrderKeys.Modules(5, 1, "src");
        ByteString Raw(params byte[] bytes) => ByteString.CopyFrom(bytes);
        var keys = shape switch
        {
            "too-many" => Enumerable.Range(0, EngineLimits.MaxRankedModules + 1).Select(i => EngineOrderKeys.Modules(5, 1, $"d{i:D3}")).ToArray(),
            "projection" => [Raw([1, .. valid.Span[1..]])],
            "short" => [Raw(valid.Span[..12].ToArray())],
            "no-directory" => [Raw(valid.Span[..13].ToArray())],
            "utf8" => [Raw([.. valid.Span[..13], 0xC3, 0x28])],
            "repeated" => [valid, valid],
            "descending" => [EngineOrderKeys.Modules(5, 1, "src/b"), EngineOrderKeys.Modules(5, 1, "src/a")],
            "other-group" => [valid, EngineOrderKeys.Modules(1, 3, "lib")],
            _ => [EngineOrderKeys.Modules(5, 99, "lib")]
        };
        Assert.Null(ModuleRankingCut.Candidates(List(keys), first.Group));
        // The same list without its fault is valid.
        Assert.NotNull(ModuleRankingCut.Candidates(List(shape == "too-many" ? keys[..^1] : [valid]), first.Group));
    }

    // A list that names one module twice, adjacent or not, is invalid although its keys ascend, since the two keys differ in their
    // scores. The same directory in two repositories, and nested directories of one repository, are different modules.
    [Fact]
    public void A_module_named_twice_makes_the_list_invalid()
    {
        var (first, _, _) = Groups();
        Assert.Null(ModuleRankingCut.Candidates(List([EngineOrderKeys.Modules(9, 1, "src"), EngineOrderKeys.Modules(5, 1, "src")]), first.Group));
        Assert.Null(ModuleRankingCut.Candidates(List([EngineOrderKeys.Modules(9, 1, "."), EngineOrderKeys.Modules(7, 2, "src"),
            EngineOrderKeys.Modules(-1, 1, ".")]), first.Group));

        var modules = Valid([EngineOrderKeys.Modules(9, 1, "src"), EngineOrderKeys.Modules(7, 2, "src"), EngineOrderKeys.Modules(5, 1, "src/a"),
            EngineOrderKeys.Modules(5, 2, "src/a")], first);
        Assert.Equal([(1ul, "src", 0u), (2ul, "src", 1u), (1ul, "src/a", 2u), (2ul, "src/a", 3u)], Modules(Assert.Single(ModuleRankingCut.Cut([modules]))));
    }

    // The cut orders the modules of every list by their keys as unsigned bytes, which is score descending, a negative score last; a
    // module's rank is its position, and each group receives its own modules with gaps where other groups' modules lie.
    [Fact]
    public void Cut_ranks_modules_by_key_order_with_gaps_per_group()
    {
        var (first, second, third) = Groups();
        var lists = new[]
        {
            Valid([EngineOrderKeys.Modules(9, 1, "a"), EngineOrderKeys.Modules(5, 2, "b"), EngineOrderKeys.Modules(-1, 1, "neg")], first),
            Valid([EngineOrderKeys.Modules(7, 3, "c"), EngineOrderKeys.Modules(0.5f, 3, "d")], second),
            Valid([EngineOrderKeys.Modules(6, 4, "e")], third)
        };
        var rankings = ModuleRankingCut.Cut(lists);
        Assert.Equal([(1ul, "a", 0u), (2ul, "b", 3u), (1ul, "neg", 5u)], Modules(rankings[0]));
        Assert.Equal([(3ul, "c", 1u), (3ul, "d", 4u)], Modules(rankings[1]));
        Assert.Equal([(4ul, "e", 2u)], Modules(rankings[2]));
    }

    // Modules of equal score order by repository ID, then by directory bytes, across groups as within one.
    [Fact]
    public void Equal_scores_order_by_repository_then_directory_across_groups()
    {
        var (first, second, third) = Groups();
        var lists = new[]
        {
            Valid([EngineOrderKeys.Modules(3, 1, "z"), EngineOrderKeys.Modules(3, 2, "b"), EngineOrderKeys.Modules(3, 2, "b/c")], first),
            Valid([EngineOrderKeys.Modules(3, 3, ".")], second),
            Valid([EngineOrderKeys.Modules(3, 4, "a")], third)
        };
        var rankings = ModuleRankingCut.Cut(lists);
        Assert.Equal([(1ul, "z", 0u), (2ul, "b", 1u), (2ul, "b/c", 2u)], Modules(rankings[0]));
        Assert.Equal([(3ul, ".", 3u)], Modules(rankings[1])); Assert.Equal([(4ul, "a", 4u)], Modules(rankings[2]));
    }

    // Of several full lists the cut keeps the first hundred keys over all of them; a group none of whose modules is among them, and a
    // group without candidates, receive an empty ranking.
    [Fact]
    public void Cut_keeps_the_first_hundred_of_several_lists()
    {
        var (first, second, third) = Groups();
        var high = Valid([.. Enumerable.Range(0, 100).Select(i => EngineOrderKeys.Modules(1000 - 2 * i, 1, $"m{i:D3}"))], first);
        var interleaved = Valid([.. Enumerable.Range(0, 100).Select(i => EngineOrderKeys.Modules(999 - 2 * i, 3, $"m{i:D3}"))], second);
        var low = Valid([.. Enumerable.Range(0, 100).Select(i => EngineOrderKeys.Modules(-i, 4, $"m{i:D3}"))], third);
        var rankings = ModuleRankingCut.Cut([high, interleaved, low]);
        Assert.Equal(Enumerable.Range(0, 50).Select(i => (1ul, $"m{i:D3}", (uint)(2 * i))), Modules(rankings[0]));
        Assert.Equal(Enumerable.Range(0, 50).Select(i => (3ul, $"m{i:D3}", (uint)(2 * i + 1))), Modules(rankings[1]));
        Assert.NotNull(rankings[2]); Assert.Empty(rankings[2].Modules);
        Assert.Equal(EngineLimits.MaxRankedModules, rankings.Sum(x => x.Modules.Count));

        var withEmpty = ModuleRankingCut.Cut([Valid([EngineOrderKeys.Modules(1, 1, "a")], first), Valid([], second)]);
        Assert.Equal([(1ul, "a", 0u)], Modules(withEmpty[0])); Assert.Empty(withEmpty[1].Modules);
        Assert.Empty(ModuleRankingCut.Cut([]));
    }

    // The cut is the candidates of every list sorted by key as unsigned bytes, stably in the order of the lists, cut at the first
    // hundred: here six groups of two repositories each, with scores that tie within and across lists, the same directories in every
    // repository, lists of random lengths, one of them empty, and in total fewer than a hundred candidates (seed 1) or more.
    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)]
    public void Cut_is_the_stable_order_of_every_candidate_cut_at_the_first_hundred(int seed)
    {
        var random = new Random(seed);
        var work = Pairs(6);
        var lists = work.Select((group, index) =>
        {
            var repositories = group.Group.Builds.Select(x => (ulong)x.RepositoryId).ToArray();
            var names = repositories.SelectMany(repository => new[] { "." }.Concat(Enumerable.Range(0, 59).Select(i => $"d{i:D2}"))
                .Select(directory => (Repository: repository, Directory: directory))).OrderBy(_ => random.Next()).ToArray();
            var count = index == 2 ? 0 : seed == 1 ? random.Next(1, 16) : random.Next(1, EngineLimits.MaxRankedModules + 1);
            return Valid([.. names.Take(count).Select(x => EngineOrderKeys.Modules(random.Next(5), x.Repository, x.Directory)).Order(SearchRankComparer.Instance)], group);
        }).ToArray();
        Assert.Equal(seed == 1, lists.Sum(x => x.Count) < EngineLimits.MaxRankedModules);
        AssertCut(lists);
    }

    // Of equal keys in two lists the earlier list's comes first, as in a stable sort; valid lists of two groups never share a key, since
    // the groups pin different repositories.
    [Fact]
    public void Equal_keys_in_two_lists_order_by_list()
    {
        var (first, _, third) = Groups();
        var keys = new[] { EngineOrderKeys.Modules(5, 1, "a"), EngineOrderKeys.Modules(5, 2, "a"), EngineOrderKeys.Modules(3, 1, "b") };
        var lists = new[] { Valid(keys, first), Valid([EngineOrderKeys.Modules(4, 4, "c")], third), Valid(keys[1..], first) };
        var rankings = ModuleRankingCut.Cut(lists);
        Assert.Equal([(1ul, "a", 0u), (2ul, "a", 1u), (1ul, "b", 4u)], Modules(rankings[0]));
        Assert.Equal([(4ul, "c", 3u)], Modules(rankings[1])); Assert.Equal([(2ul, "a", 2u), (1ul, "b", 5u)], Modules(rankings[2]));
        AssertCut(lists);
    }

    // A part has four document frequencies per term.
    [Fact]
    public void A_part_counts_four_document_frequencies_per_term()
    {
        Assert.Equal(0, ModuleRankingCut.Terms(new()));
        Assert.Equal(3, ModuleRankingCut.Terms(new() { DocumentFrequencies = { Enumerable.Repeat(1ul, 12) } }));
    }

    // The boundary part of two terms is valid: document frequencies equal to the module count and to their fields' token sums, name
    // matches of both pinned repositories in ascending order covering one and both terms, one with a namespace of exactly
    // MaxRepositoryNameBytes UTF-8 bytes in two-byte characters. So are a part without terms, as a node without module text sends it,
    // and a part without name matches. Its revision and the value of its 32-byte digest are compared across parts, not checked alone.
    [Fact]
    public void A_part_at_every_bound_of_the_engine_rules_is_valid()
    {
        var (first, _, _) = Groups();
        var part = Boundary();
        Assert.Same(part, ModuleRankingCut.Part(part, first.Group));
        var noTerms = new ModuleStatisticsPart { Revision = 1, TermsDigest = ByteString.CopyFrom(new byte[32]), FieldTokens = { 0, 0, 0, 0 } };
        Assert.Same(noTerms, ModuleRankingCut.Part(noTerms, first.Group));
        var noNames = Boundary(); noNames.Names.Clear(); noNames.Revision = 99; noNames.TermsDigest = ByteString.CopyFrom([.. Enumerable.Repeat((byte)0xFF, 32)]);
        Assert.Same(noNames, ModuleRankingCut.Part(noNames, first.Group));
    }

    // A part that breaks one rule the engine applies to a part of a RankModules request, and only that rule, is invalid: no part, a terms
    // digest that is not the 32 bytes of a SHA-256 (none, one byte less or one more), other than four field token sums, document
    // frequencies that are not four per term, a document frequency over the module count or over its field's token sum (here the second
    // term's), name matches that repeat or descend, a name match that covers no term or more than the part's terms, a namespace one byte
    // over MaxRepositoryNameBytes, and a name match of a repository the group does not pin: another group's, an unknown one or the
    // invalid ID 0.
    [Theory]
    [InlineData("missing")] [InlineData("no-digest")] [InlineData("short-digest")] [InlineData("long-digest")]
    [InlineData("three-field-tokens")] [InlineData("five-field-tokens")] [InlineData("nine-frequencies")]
    [InlineData("over-modules")] [InlineData("over-field-tokens")] [InlineData("repeated-name")] [InlineData("descending-names")]
    [InlineData("uncovered")] [InlineData("over-covered")] [InlineData("long-namespace")] [InlineData("other-group")]
    [InlineData("unknown-repository")] [InlineData("zero-repository")]
    public void A_part_that_breaks_one_engine_rule_is_invalid(string rule)
    {
        var (first, _, _) = Groups();
        var part = Boundary();
        switch (rule)
        {
            case "missing": part = null; break;
            case "no-digest": part.TermsDigest = ByteString.Empty; break;
            case "short-digest": part.TermsDigest = ByteString.CopyFrom(new byte[31]); break;
            case "long-digest": part.TermsDigest = ByteString.CopyFrom(new byte[33]); break;
            case "three-field-tokens": part.FieldTokens.RemoveAt(3); break;
            case "five-field-tokens": part.FieldTokens.Add(6); break;
            case "nine-frequencies": part.DocumentFrequencies.Add(0); break;
            case "over-modules": part.Modules = 5; break;
            case "over-field-tokens": part.FieldTokens[1] = 1; break;
            case "repeated-name": part.Names[1].RepositoryId = 1; break;
            case "descending-names": part.Names[0].RepositoryId = 2; part.Names[1].RepositoryId = 1; break;
            case "uncovered": part.Names[0].Covered = 0; break;
            case "over-covered": part.Names[1].Covered = 3; break;
            case "long-namespace": part.Names[1].Namespace += "a"; break;
            case "other-group": part.Names[1].RepositoryId = 3; break;
            case "unknown-repository": part.Names[1].RepositoryId = 99; break;
            default: part.Names[0].RepositoryId = 0; break;
        }
        Assert.Null(ModuleRankingCut.Part(part, first.Group));
    }

    // Two terms; repositories 1 and 2, those of the first group of Groups.
    private static ModuleStatisticsPart Boundary() => new()
    {
        Revision = 1, TermsDigest = ByteString.CopyFrom(new byte[32]), Modules = 6, FieldTokens = { 6, 2, 6, 4 }, DocumentFrequencies = { 6, 0, 6, 0, 1, 2, 3, 4 },
        Names =
        {
            new RepositoryNameMatch { RepositoryId = 1, Namespace = "corfedo", Leaf = true, Covered = 2 },
            new RepositoryNameMatch { RepositoryId = 2, Namespace = string.Concat(Enumerable.Repeat("ł", EngineLimits.MaxRepositoryNameBytes / 2)), Covered = 1 }
        }
    };

    // The planned work of three groups on separate nodes: repositories 1 and 2, repository 3, repository 4.
    private static (SearchGroupWork First, SearchGroupWork Second, SearchGroupWork Third) Groups()
    {
        var a = Node("a"); var b = Node("b"); var c = Node("c");
        using var budget = new ReadBudget(new() { Deadline = TimeSpan.FromMinutes(1), MaximumDeadline = TimeSpan.FromMinutes(1) }, null, null, CancellationToken.None);
        var work = SearchExecutionGroups.Create(Snapshot(Route(1, [a]), Route(2, [a]), Route(3, [b]), Route(4, [c])), new(), budget,
            new TreeSearch(new() { MatchAll = new() }, new() { PageSize = 20 })).Work;
        SearchGroupWork Holding(long repository) => work.Single(x => x.Group.Builds.Any(b => b.RepositoryId == repository));
        return (Holding(1), Holding(3), Holding(4));
    }
    private static ModuleCandidates List(IEnumerable<ByteString> keys) => new() { Modules = { keys.Select(x => new RankedModule { Order = x }) } };
    // The planned work of groups on separate nodes, each with two repositories: 1 and 2, 3 and 4, ...
    private static SearchGroupWork[] Pairs(int groups)
    {
        using var budget = new ReadBudget(new() { Deadline = TimeSpan.FromMinutes(1), MaximumDeadline = TimeSpan.FromMinutes(1) }, null, null, CancellationToken.None);
        var routes = Enumerable.Range(0, groups).SelectMany(group => { var node = Node($"n{group}"); return new[] { Route(2 * group + 1, [node]), Route(2 * group + 2, [node]) }; });
        var work = SearchExecutionGroups.Create(Snapshot([.. routes]), new(), budget, new TreeSearch(new() { MatchAll = new() }, new() { PageSize = 20 })).Work;
        return [.. Enumerable.Range(0, groups).Select(group => Assert.Single(work, x => x.Group.Holds((ulong)(2 * group + 1)) && x.Group.Holds((ulong)(2 * group + 2))))];
    }
    private static ModuleCandidateList Valid(ByteString[] keys, SearchGroupWork work) =>
        Assert.IsType<ModuleCandidateList>(ModuleRankingCut.Candidates(List(keys), work.Group));
    // The cut of the lists equals every list's candidates sorted stably by key in the order of the lists, cut at the first hundred, each
    // module with its repository and directory decoded from its key.
    private static void AssertCut(IReadOnlyList<ModuleCandidateList> lists)
    {
        var sorted = lists.SelectMany((list, index) => list.Select(key => (List: index, Key: key)))
            .OrderBy(x => x.Key, SearchRankComparer.Instance).Take(EngineLimits.MaxRankedModules)
            .Select((x, rank) => (x.List, Module: (BinaryPrimitives.ReadUInt64BigEndian(x.Key.Span[5..13]), Encoding.UTF8.GetString(x.Key.Span[13..]), (uint)rank)))
            .ToArray();
        var rankings = ModuleRankingCut.Cut(lists);
        for (var list = 0; list < lists.Count; list++) Assert.Equal(sorted.Where(x => x.List == list).Select(x => x.Module), Modules(rankings[list]));
    }
    private static (ulong, string, uint)[] Modules(ModuleRanking ranking) => [.. ranking.Modules.Select(x => (x.RepositoryId, x.Directory, x.Rank))];
}
