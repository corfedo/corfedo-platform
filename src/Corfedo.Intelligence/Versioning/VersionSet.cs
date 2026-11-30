using System.Globalization;
using System.Numerics;

namespace Corfedo.Intelligence.Versioning;

/// <summary>
/// How a declared range relates to an advisory's affected versions: every version the range admits is affected
/// (contained), some are (partial), none is (disjoint), the range admits no version (empty), or the relation is not
/// modelled (undecidable: the sets are over different orders).
/// </summary>
public enum VersionSetRelation { Contained, Partial, Disjoint, Empty, Undecidable }

/// <summary>
/// A boundary of a version set: a version, or a cut that lies between versions and is none of them (PEP 440: after every
/// version of one release, which no version text names).
/// </summary>
public sealed class VersionBound
{
    internal VersionBound(object value, string? text)
    {
        Value = value;
        Text = text;
    }

    internal object Value { get; }

    /// <summary>The version text; null for a cut.</summary>
    public string? Text { get; }

    internal bool IsCut => Text is null;

    public override string ToString() => Text ?? $"after {Value}";
}

/// <summary>
/// The total order version sets are defined over: the versions of one <see cref="VersionScheme"/> without labels that the
/// ecosystem's matching ignores (SemVer build metadata, PEP 440 local labels), with the cuts its range grammar needs. A
/// gap between two adjacent bounds holds no version when the upper one is the lower one's successor, or the lower end of
/// the order.
/// </summary>
public abstract class VersionDomain
{
    /// <summary>npm versions: strict SemVer 2.0 precedence. <c>x.y.z</c> is followed by <c>x.y.(z+1)-0</c>, a prerelease <c>p</c> by
    /// <c>p.0</c>.</summary>
    public static VersionDomain Npm { get; } = new SemVerDomain();

    /// <summary>
    /// PEP 440 public versions, with a cut after every version of a release. A development release is followed by the next
    /// development release, any other version by its first post-release's <c>.dev0</c>.
    /// </summary>
    public static VersionDomain Pep440 { get; } = new Pep440Domain();

    /// <summary>The scheme whose order this is; an advisory range ordered by another scheme is not modelled.</summary>
    public abstract VersionScheme Scheme { get; }

    /// <summary>The bound a version text names; null for text the scheme does not accept or that carries a label.</summary>
    internal abstract VersionBound? Version(string text);

    /// <summary>Whether the text is a version with a label: matching names it by its exact text, which the order does not model.</summary>
    internal abstract bool Labelled(string text);

    internal abstract int Compare(VersionBound x, VersionBound y);

    // The smallest version.
    internal abstract VersionBound Minimum { get; }

    // The version immediately after a version, or null for a cut, which has none.
    internal abstract VersionBound? Successor(VersionBound bound);

    /// <summary>Whether the open gap between two adjacent bounds (null: the ends of the order) holds no version.</summary>
    internal bool EmptyGap(VersionBound? lower, VersionBound? upper) =>
        upper is not null && (lower is null ? !upper.IsCut && Compare(upper, Minimum) <= 0 : Successor(lower) is { } next && Compare(next, upper) == 0);

    private sealed class SemVerDomain : VersionDomain
    {
        public override VersionScheme Scheme => VersionSchemes.SemVer;

        internal override VersionBound? Version(string text) =>
            !Labelled(text) && StrictSemVer.Parse(text) is { } version ? new(version, text) : null;

        internal override bool Labelled(string text) => text.Contains('+', StringComparison.Ordinal);

        internal override int Compare(VersionBound x, VersionBound y) => Math.Sign(((StrictSemVer)x.Value).CompareTo((StrictSemVer)y.Value));

        internal override VersionBound Minimum { get; } = new(StrictSemVer.Parse("0.0.0-0")!, "0.0.0-0");

        internal override VersionBound Successor(VersionBound bound)
        {
            var version = (StrictSemVer)bound.Value;
            var text = version.Prerelease.Count == 0
                ? $"{version.Major}.{version.Minor}.{BigInteger.Parse(version.Patch, CultureInfo.InvariantCulture) + 1}-0"
                : version + ".0";
            return Version(text)!;
        }
    }

    private sealed class Pep440Domain : VersionDomain
    {
        public override VersionScheme Scheme => VersionSchemes.Pep440;

        internal override VersionBound? Version(string text) =>
            Pep440Version.Parse(text) is { Local: null } version ? new(version, text) : null;

        internal override bool Labelled(string text) => Pep440Version.Parse(text) is { Local: not null };

        // A cut compares with a version by release: every version of the cut's release lies below it.
        internal override int Compare(VersionBound x, VersionBound y)
        {
            Pep440Version a = (Pep440Version)x.Value, b = (Pep440Version)y.Value;
            if (!x.IsCut && !y.IsCut) return Math.Sign(a.CompareTo(b));
            var release = CompareRelease(a, b);
            if (x.IsCut && y.IsCut) return release;
            return x.IsCut ? release >= 0 ? 1 : -1 : release <= 0 ? -1 : 1;
        }

        internal override VersionBound Minimum { get; } = new(Pep440Version.Parse("0.dev0")!, "0.dev0");

        internal override VersionBound? Successor(VersionBound bound)
        {
            if (bound.IsCut) return null;
            var v = (Pep440Version)bound.Value;
            var text = Text(v.Epoch, v.Release) + (v.PreLetter is null ? "" : v.PreLetter + v.PreNumber)
                + (v.Dev is { } dev ? (v.Post is { } post ? $".post{post}" : "") + $".dev{dev + 1}"
                    : $".post{(v.Post is { } p ? p + 1 : 0)}.dev0");
            return Version(text);
        }

        private static int CompareRelease(Pep440Version x, Pep440Version y)
        {
            var c = x.Epoch.CompareTo(y.Epoch);
            for (var i = 0; c == 0 && i < Math.Max(x.Release.Count, y.Release.Count); i++)
                c = (i < x.Release.Count ? x.Release[i] : 0).CompareTo(i < y.Release.Count ? y.Release[i] : 0);
            return Math.Sign(c);
        }
    }

    /// <summary>The text of a PEP 440 release.</summary>
    internal static string Text(BigInteger epoch, IEnumerable<BigInteger> release) =>
        (epoch.IsZero ? "" : $"{epoch}!") + string.Join('.', release.Select(x => x.ToString(CultureInfo.InvariantCulture)));

    /// <summary>The cut after every PEP 440 version of the release.</summary>
    internal static VersionBound AfterRelease(BigInteger epoch, IReadOnlyList<BigInteger> release) => new(Pep440Version.Parse(Text(epoch, release))!, null);
}

/// <summary>One interval of a version set; a null bound is the end of the order, and a cut is never inclusive.</summary>
internal readonly record struct VersionInterval
{
    public VersionInterval(VersionBound? lower, bool lowerInclusive, VersionBound? upper, bool upperInclusive)
    {
        Lower = lower;
        LowerInclusive = lowerInclusive && lower is { IsCut: false };
        Upper = upper;
        UpperInclusive = upperInclusive && upper is { IsCut: false };
    }

    public VersionBound? Lower { get; }
    public bool LowerInclusive { get; }
    public VersionBound? Upper { get; }
    public bool UpperInclusive { get; }

    public static VersionInterval Point(VersionBound version) => new(version, true, version, true);
}

/// <summary>
/// A set of versions of one <see cref="VersionDomain"/>: a union of intervals. Relations are decided exactly on the
/// elementary segments between the sorted bounds of both sets: every bound that is a version, and every gap between
/// adjacent bounds that holds a version.
/// </summary>
public sealed class VersionSet
{
    private readonly VersionInterval[] _intervals;

    private VersionSet(VersionDomain domain, VersionInterval[] intervals)
    {
        Domain = domain;
        _intervals = intervals;
    }

    public VersionDomain Domain { get; }

    internal IReadOnlyList<VersionInterval> Intervals => _intervals;

    public static VersionSet All(VersionDomain domain) => new(domain, [new(null, false, null, false)]);

    public static VersionSet None(VersionDomain domain) => new(domain, []);

    internal static VersionSet Of(VersionDomain domain, IEnumerable<VersionInterval> intervals)
    {
        var set = new VersionSet(domain, [.. intervals]);
        return new(domain, [.. set._intervals.Where(x => set.Segments([x]).Any(s => s.In(x, domain)))]);
    }

    /// <summary>Whether the set holds no version.</summary>
    public bool IsEmpty => !Segments(_intervals).Any(s => In(_intervals, s));

    /// <summary>Whether the set holds the version the text names; false for text outside the domain.</summary>
    public bool Contains(string version) =>
        Domain.Version(version) is { } bound && In(_intervals, new Segment(bound, bound, true));

    /// <summary>The version texts of the set's bounds, in order.</summary>
    public IEnumerable<string> Bounds => Breakpoints(_intervals).Select(x => x.Text).OfType<string>();

    public VersionSet Union(VersionSet other) => new(Same(other), [.. _intervals, .. other._intervals]);

    public VersionSet Intersect(VersionSet other)
    {
        var domain = Same(other);
        List<VersionInterval> result = [];
        foreach (var a in _intervals)
            foreach (var b in other._intervals)
            {
                var (lower, lowerInclusive) = a.Lower is null ? (b.Lower, b.LowerInclusive) : b.Lower is null ? (a.Lower, a.LowerInclusive)
                    : domain.Compare(a.Lower, b.Lower) switch
                    {
                        > 0 => (a.Lower, a.LowerInclusive), < 0 => (b.Lower, b.LowerInclusive), _ => (a.Lower, a.LowerInclusive && b.LowerInclusive)
                    };
                var (upper, upperInclusive) = a.Upper is null ? (b.Upper, b.UpperInclusive) : b.Upper is null ? (a.Upper, a.UpperInclusive)
                    : domain.Compare(a.Upper, b.Upper) switch
                    {
                        < 0 => (a.Upper, a.UpperInclusive), > 0 => (b.Upper, b.UpperInclusive), _ => (a.Upper, a.UpperInclusive && b.UpperInclusive)
                    };
                result.Add(new(lower, lowerInclusive, upper, upperInclusive));
            }
        return Of(domain, result);
    }

    /// <summary>Whether some version is in both sets.</summary>
    public bool Overlaps(VersionSet other)
    {
        if (other.Domain != Domain) return false;
        VersionInterval[] both = [.. _intervals, .. other._intervals];
        return Segments(both).Any(s => In(_intervals, s) && In(other._intervals, s));
    }

    /// <summary>This set's relation to <paramref name="affected"/>, read as a range against an advisory's affected versions.</summary>
    public VersionSetRelation RelationTo(VersionSet affected)
    {
        if (affected.Domain != Domain) return VersionSetRelation.Undecidable;
        bool any = false, all = true, some = false;
        foreach (var segment in Segments([.. _intervals, .. affected._intervals]))
        {
            if (!In(_intervals, segment)) continue;
            any = true;
            if (In(affected._intervals, segment)) some = true;
            else all = false;
        }
        return !any ? VersionSetRelation.Empty : all ? VersionSetRelation.Contained : some ? VersionSetRelation.Partial : VersionSetRelation.Disjoint;
    }

    public override string ToString() => _intervals.Length == 0 ? "{}" : string.Join(" ∪ ", _intervals.Select(x =>
        $"{(x.LowerInclusive ? "[" : "(")}{x.Lower?.ToString() ?? "-∞"}, {x.Upper?.ToString() ?? "∞"}{(x.UpperInclusive ? "]" : ")")}"));

    private VersionDomain Same(VersionSet other) =>
        other.Domain == Domain ? Domain : throw new InvalidOperationException("Version sets of different domains are combined.");

    // An elementary segment: a version bound (A = B), or the open gap between adjacent bounds, null being an end of the order.
    private readonly record struct Segment
    {
        public Segment(VersionBound? a, VersionBound? b, bool isPoint) => (A, B, IsPoint) = (a, b, isPoint);

        public VersionBound? A { get; }
        public VersionBound? B { get; }
        public bool IsPoint { get; }

        public bool In(VersionInterval x, VersionDomain d) => IsPoint
            ? (x.Lower is null || d.Compare(x.Lower, A!) is var c && (c < 0 || c == 0 && x.LowerInclusive))
                && (x.Upper is null || d.Compare(x.Upper, A!) is var e && (e > 0 || e == 0 && x.UpperInclusive))
            : (x.Lower is null || A is not null && d.Compare(x.Lower, A) <= 0) && (x.Upper is null || B is not null && d.Compare(x.Upper, B) >= 0);
    }

    private bool In(VersionInterval[] intervals, Segment segment) => intervals.Any(x => segment.In(x, Domain));

    private List<VersionBound> Breakpoints(IEnumerable<VersionInterval> intervals)
    {
        var all = intervals.SelectMany(x => new[] { x.Lower, x.Upper }).OfType<VersionBound>().ToList();
        all.Sort(Domain.Compare);
        List<VersionBound> result = [];
        foreach (var bound in all)
            if (result.Count == 0 || Domain.Compare(result[^1], bound) != 0) result.Add(bound);
        return result;
    }

    private IEnumerable<Segment> Segments(IEnumerable<VersionInterval> intervals)
    {
        VersionBound? previous = null;
        foreach (var bound in Breakpoints(intervals))
        {
            if (!Domain.EmptyGap(previous, bound)) yield return new(previous, bound, false);
            if (!bound.IsCut) yield return new(bound, bound, true);
            previous = bound;
        }
        yield return new(previous, null, false);
    }
}
