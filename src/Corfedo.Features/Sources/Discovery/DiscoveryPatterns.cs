using Corfedo.Features.Repositories.Names;

namespace Corfedo.Features.Sources.Discovery;

/// <summary>
/// A rule's compiled include and exclude globs. One instance matches one provider page or preview and spends one work budget.
/// </summary>
internal sealed class DiscoveryPatterns
{
    // A page holds at most 100 names of at most 512 characters; a rule at most 40 patterns of at most 256 characters. One glob
    // match spends at most the name length, one step per (name position, pattern position) pair and the trailing pattern.
    private const long PageWork = 100L * 40 * (512 + 513 * 257 + 256);
    private readonly int[][] _include;
    private readonly int[][] _exclude;
    private long _remaining = PageWork;

    public DiscoveryPatterns(IReadOnlyList<string> include, IReadOnlyList<string> exclude)
    {
        _include = include.Select(RepositoryGlob.Compile).ToArray();
        _exclude = exclude.Select(RepositoryGlob.Compile).ToArray();
    }

    public bool Matches(string name)
    {
        if (_include.Length > 0 && !_include.Any(x => RepositoryGlob.Matches(name, x, ref _remaining))) return false;
        return !_exclude.Any(x => RepositoryGlob.Matches(name, x, ref _remaining));
    }
}
