using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace Corfedo.Intelligence.Versioning;

/// <summary>
/// A PEP 440 version, ordered by the sort key of the reference implementation (<c>packaging</c>): epoch, release without
/// trailing zeros, prerelease, post-release, development release and local label. Numbers have arbitrary size. Matching a
/// candidate against a bound ignores the candidate's local label unless the bound has one, as PEP 440 specifiers do.
/// </summary>
public sealed partial class Pep440Version : IComparable<Pep440Version>
{
    [GeneratedRegex("""
        ^\s*v?
        (?:(?<epoch>[0-9]+)!)?
        (?<release>[0-9]+(?:\.[0-9]+)*)
        (?:[-_.]?(?<pre_l>alpha|a|beta|b|preview|pre|c|rc)[-_.]?(?<pre_n>[0-9]+)?)?
        (?:-(?<post_n1>[0-9]+)|[-_.]?(?<post_l>post|rev|r)[-_.]?(?<post_n2>[0-9]+)?)?
        (?:[-_.]?(?<dev_l>dev)[-_.]?(?<dev_n>[0-9]+)?)?
        (?:\+(?<local>[a-z0-9]+(?:[-_.][a-z0-9]+)*))?
        \s*$
        """, RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    private Pep440Version() { }

    public BigInteger Epoch { get; private init; }
    // As written, trailing zeros included; ordering ignores them.
    public IReadOnlyList<BigInteger> Release { get; private init; } = [];
    // Normalized letter a, b or rc.
    public string? PreLetter { get; private init; }
    public BigInteger PreNumber { get; private init; }
    public BigInteger? Post { get; private init; }
    public BigInteger? Dev { get; private init; }
    public string? Local { get; private init; }

    public bool IsPrerelease => PreLetter is not null || Dev is not null;

    public static Pep440Version? Parse(string text)
    {
        var m = Pattern().Match(text);
        if (!m.Success) return null;
        static BigInteger Number(Group g) => g.Success ? BigInteger.Parse(g.Value, CultureInfo.InvariantCulture) : BigInteger.Zero;
        return new()
        {
            Epoch = Number(m.Groups["epoch"]),
            Release = [.. m.Groups["release"].Value.Split('.').Select(x => BigInteger.Parse(x, CultureInfo.InvariantCulture))],
            PreLetter = m.Groups["pre_l"].Success ? m.Groups["pre_l"].Value.ToLowerInvariant() switch
            {
                "alpha" or "a" => "a", "beta" or "b" => "b", _ => "rc"
            } : null,
            PreNumber = Number(m.Groups["pre_n"]),
            Post = m.Groups["post_n1"].Success ? Number(m.Groups["post_n1"]) : m.Groups["post_l"].Success ? Number(m.Groups["post_n2"]) : null,
            Dev = m.Groups["dev_l"].Success ? Number(m.Groups["dev_n"]) : null,
            Local = m.Groups["local"].Success ? m.Groups["local"].Value.ToLowerInvariant() : null
        };
    }

    public int CompareTo(Pep440Version? other)
    {
        if (other is null) return 1;
        var c = ComparePublic(other);
        return c != 0 ? c : CompareLocal(Local, other.Local);
    }

    /// <summary>This version as a candidate against a bound: a bound without a local label matches every local label of its version.</summary>
    public int CompareAsCandidate(Pep440Version bound) => bound.Local is null ? ComparePublic(bound) : CompareTo(bound);

    /// <summary>The text of a version without its local label; text that does not parse with one is returned unchanged.</summary>
    public static string WithoutLocal(string text) => Parse(text) is { Local: not null } ? text[..text.IndexOf('+')] : text;

    private int ComparePublic(Pep440Version other)
    {
        var c = Epoch.CompareTo(other.Epoch);
        if (c == 0) c = CompareRelease(Release, other.Release);
        if (c == 0) c = PreKey().CompareTo(other.PreKey());
        if (c == 0) c = CompareOptional(Post, other.Post, missingFirst: true);
        if (c == 0) c = CompareOptional(Dev, other.Dev, missingFirst: false);
        return c;
    }

    // Without a prerelease, a development release of a final version sorts before every prerelease of it (1.0.dev0 <
    // 1.0a1) and anything else sorts after all of them (1.0 > 1.0rc1).
    private (int Rank, string Letter, BigInteger Number) PreKey() =>
        PreLetter is not null ? (0, PreLetter, PreNumber) : Post is null && Dev is not null ? (-1, "", 0) : (1, "", 0);

    private static int CompareRelease(IReadOnlyList<BigInteger> x, IReadOnlyList<BigInteger> y)
    {
        for (var i = 0; i < Math.Max(x.Count, y.Count); i++)
        {
            var c = (i < x.Count ? x[i] : 0).CompareTo(i < y.Count ? y[i] : 0);
            if (c != 0) return c;
        }
        return 0;
    }

    private static int CompareOptional(BigInteger? x, BigInteger? y, bool missingFirst) => (x, y) switch
    {
        (null, null) => 0,
        (null, _) => missingFirst ? -1 : 1,
        (_, null) => missingFirst ? 1 : -1,
        _ => x.Value.CompareTo(y.Value)
    };

    // No label sorts first. Labels compare segment by segment: numeric segments numerically and above alphanumeric ones,
    // alphanumeric ones ordinally; a label that is a prefix of the other sorts first.
    private static int CompareLocal(string? x, string? y)
    {
        if (x is null || y is null) return (x is null ? 0 : 1) - (y is null ? 0 : 1);
        string[] xs = x.Split('.', '-', '_'), ys = y.Split('.', '-', '_');
        for (var i = 0; i < Math.Min(xs.Length, ys.Length); i++)
        {
            bool xn = xs[i].All(char.IsAsciiDigit), yn = ys[i].All(char.IsAsciiDigit);
            var c = xn && yn ? BigInteger.Parse(xs[i], CultureInfo.InvariantCulture).CompareTo(BigInteger.Parse(ys[i], CultureInfo.InvariantCulture))
                : xn ? 1 : yn ? -1 : string.CompareOrdinal(xs[i], ys[i]);
            if (c != 0) return c;
        }
        return xs.Length.CompareTo(ys.Length);
    }
}
