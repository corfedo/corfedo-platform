using System.Buffers.Binary;
using System.Collections;
using System.Text;
using System.Text.Unicode;
using Corfedo.Engine.Protocol.V1;
using Google.Protobuf;
using Google.Protobuf.Collections;

namespace Corfedo.Features.Search.Execution;

/// <summary>
/// A node's candidate list validated for the group it answered by <see cref="ModuleRankingCut.Candidates"/>: its module keys, in order.
/// The cut reads the repository and directory of only the modules it keeps.
/// </summary>
public sealed class ModuleCandidateList : IReadOnlyList<ByteString>
{
    private readonly RepeatedField<RankedModule> _modules;

    internal ModuleCandidateList(RepeatedField<RankedModule> modules) => _modules = modules;

    public int Count => _modules.Count;
    public ByteString this[int index] => _modules[index].Order;
    public IEnumerator<ByteString> GetEnumerator() => _modules.Select(x => x.Order).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// The module ranking of a search over several groups, from the groups' RankModules candidate lists: the lists merge by order key as
/// unsigned bytes, lowest first, the first <see cref="EngineLimits.MaxRankedModules"/> form the cut, and a module's position in the cut
/// is its rank. Each group's Search receives its own modules of the cut with their ranks. The gateway reads no score. It applies the
/// engine's acceptance rules for the statistics parts of a RankModules request for one part (<see cref="Part"/>) and for the agreement of
/// the parts in ranking revision, terms digest and term count (<see cref="Agree"/>). It does not sum the parts: a node sums those of its
/// request and rejects a request whose sums overflow.
/// </summary>
public static class ModuleRankingCut
{
    // A module key: byte 7, the score in 4 bytes, the repository ID in 8 bytes big-endian, then the directory's UTF-8 bytes. The bytes
    // from the repository ID on name the module.
    private const byte Projection = 7;
    private const int RepositoryOffset = 5;
    private const int DirectoryOffset = 13;
    // A part's terms digest is the SHA-256 of the module text's terms, so it has 32 bytes. A node compares it with the digest it computes
    // for the query and rejects a part with any other.
    private const int TermsDigestBytes = 32;

    // A node's statistics part for the group it answered, to forward unchanged to every group's RankModules; null when a node would
    // reject a RankModules request that carries it: no part, a terms digest that is not TermsDigestBytes long, other than four field
    // token sums, document frequencies that are not four per term, a document frequency over the part's module count or over its field's
    // token sum, name matches that do not ascend strictly by repository ID, a name match that covers no term or more terms than the part
    // has, a namespace over MaxRepositoryNameBytes UTF-8 bytes, or a name match of a repository the group does not pin. The last rule
    // also keeps the engine's rules across parts: groups pin disjoint repositories, so no repository is named in two parts, and the parts
    // together name at most the read's repositories, within the engine's bound; a pinned repository ID is a valid one. Every rank request
    // carries every part, so a part a node would reject fails only the group that sent it. The check allocates nothing.
    public static ModuleStatisticsPart? Part(ModuleStatisticsPart? part, SearchExecutionGroup group)
    {
        if (part is not { FieldTokens.Count: 4 } || part.TermsDigest.Length != TermsDigestBytes || part.DocumentFrequencies.Count % 4 != 0
            || part.Names.Count > group.Builds.Count) return null;
        var frequencies = part.DocumentFrequencies;
        for (var i = 0; i < frequencies.Count; i++)
            if (frequencies[i] > part.Modules || frequencies[i] > part.FieldTokens[i % 4]) return null;
        var terms = (uint)Terms(part);
        var names = part.Names;
        for (var i = 0; i < names.Count; i++)
        {
            var name = names[i];
            if (name.Covered == 0 || name.Covered > terms || i > 0 && names[i - 1].RepositoryId >= name.RepositoryId
                || !group.Holds(name.RepositoryId) || Encoding.UTF8.GetByteCount(name.Namespace) > EngineLimits.MaxRepositoryNameBytes) return null;
        }
        return part;
    }

    // The number of terms of a statistics part: its document frequencies hold four per term. When every group's part has none, the query
    // has no module text and there is nothing to rank.
    public static int Terms(ModuleStatisticsPart part) => part.DocumentFrequencies.Count / 4;

    // Whether the groups' statistics parts can be ranked together: every part has the ranking revision, the terms digest and the term
    // count of the first. A node rejects a RankModules request with a part that differs from its own in any of them, as during a rolling
    // update to a release that changes module scoring.
    public static bool Agree(IReadOnlyList<ModuleStatisticsPart> parts) =>
        parts.All(x => x.Revision == parts[0].Revision && x.TermsDigest == parts[0].TermsDigest && Terms(x) == Terms(parts[0]));

    // A node's candidate list for the group it answered; null when the list is not valid: more than MaxRankedModules keys, a key that is
    // not a module key, a directory that is empty or not UTF-8, keys that do not ascend strictly as unsigned bytes, a module named more
    // than once (one repository and directory under different scores), or a module of a repository the group does not pin. It checks
    // the keys in place and decodes no directory.
    public static ModuleCandidateList? Candidates(ModuleCandidates candidates, SearchExecutionGroup group)
    {
        var modules = candidates.Modules;
        if (modules.Count > EngineLimits.MaxRankedModules) return null;
        Span<int> names = stackalloc int[modules.Count];
        for (var i = 0; i < modules.Count; i++)
        {
            var key = modules[i].Order.Span;
            if (key.Length <= DirectoryOffset || key[0] != Projection || !Utf8.IsValid(key[DirectoryOffset..])
                || !group.Holds(BinaryPrimitives.ReadUInt64BigEndian(key[RepositoryOffset..DirectoryOffset]))
                || i > 0 && modules[i - 1].Order.Span.SequenceCompareTo(key) >= 0 || Named(modules, names, i)) return null;
        }
        return new(modules);
    }

    // The ranking of each list's group, in the order of the lists: the group's modules of the cut, in rank order, with their ranks in the
    // whole cut; empty for a group with no module in it. Every list holds the validated candidates of its group and is sorted, so the cut
    // merges the lists' heads and stops at MaxRankedModules modules; it decodes the directories of those modules only. Of equal keys in
    // two lists, which no two groups' valid lists share, the earlier list's comes first.
    public static IReadOnlyList<ModuleRanking> Cut(IReadOnlyList<ModuleCandidateList> lists)
    {
        var rankings = new ModuleRanking[lists.Count];
        // The position of each list's first module not yet in the cut, by that module's key.
        var heads = new PriorityQueue<int, (ByteString Key, int List)>(lists.Count, HeadOrder.Instance);
        for (var list = 0; list < lists.Count; list++)
        {
            rankings[list] = new();
            if (lists[list].Count != 0) heads.Enqueue(0, (lists[list][0], list));
        }
        for (var rank = 0u; rank < EngineLimits.MaxRankedModules && heads.TryDequeue(out var position, out var head); rank++)
        {
            var candidates = lists[head.List];
            var key = head.Key.Span;
            rankings[head.List].Modules.Add(new ModuleRank { RepositoryId = BinaryPrimitives.ReadUInt64BigEndian(key[RepositoryOffset..DirectoryOffset]),
                Directory = Encoding.UTF8.GetString(key[DirectoryOffset..]), Rank = rank });
            if (++position < candidates.Count) heads.Enqueue(position, (candidates[position], head.List));
        }
        return rankings;
    }

    // Whether a module before the i-th names the i-th's module: their bytes from the repository ID on are equal. A list holds at most
    // MaxRankedModules keys, whose name hashes the caller keeps on the stack in names; only names of equal hashes are compared.
    private static bool Named(RepeatedField<RankedModule> modules, Span<int> names, int i)
    {
        var name = modules[i].Order.Span[RepositoryOffset..];
        var hash = new HashCode();
        hash.AddBytes(name);
        names[i] = hash.ToHashCode();
        for (var j = 0; j < i; j++)
            if (names[j] == names[i] && modules[j].Order.Span[RepositoryOffset..].SequenceEqual(name)) return true;
        return false;
    }

    // Lowest key first as unsigned bytes, then the earlier list.
    private sealed class HeadOrder : IComparer<(ByteString Key, int List)>
    {
        public static HeadOrder Instance { get; } = new();
        public int Compare((ByteString Key, int List) x, (ByteString Key, int List) y)
        {
            var order = x.Key.Span.SequenceCompareTo(y.Key.Span);
            return order != 0 ? order : x.List.CompareTo(y.List);
        }
    }
}
