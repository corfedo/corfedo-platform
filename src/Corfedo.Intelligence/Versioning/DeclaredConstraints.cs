using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using Corfedo.Data.Entities.Intelligence;
using Semver;

namespace Corfedo.Intelligence.Versioning;

/// <summary>
/// A set of versions a constraint admits: a <c>depends_on:</c> qualifier's range or a GitHub Actions moving tag's release series. Admission is
/// exact for the versions it accepts; versions whose admission the model does not decide are not admitted, so a witness is never
/// claimed wrongly.
/// </summary>
public abstract partial class DeclaredConstraint
{
    public abstract VersionScheme Scheme { get; }
    public abstract bool Admits(string version);

    /// <summary>
    /// Every version the constraint admits, as a set whose membership equals <see cref="Admits"/> on the versions of its
    /// domain; null when the form has no such set.
    /// </summary>
    public virtual VersionSet? Versions => null;

    /// <summary>
    /// Whether every release of the series with the given leading numbers is admitted (true), none is (false) or some are (null);
    /// null when the constraint does not model the relation.
    /// </summary>
    public virtual bool? AdmitsSeries(IReadOnlyList<BigInteger> prefix) => null;

    /// <summary>Versions the declaration names, from which witness candidates are formed besides the entry's own versions.</summary>
    protected virtual IEnumerable<string> Named => [];

    /// <summary>
    /// The entry's relation to the declaration. Overlap needs a witness: a version the declaration admits and the entry
    /// affects, each under its own exact rules. An entry with only <c>GIT</c> ranges and no listed witness is not evaluable;
    /// anything else is unknown.
    /// </summary>
    public DeclaredOverlap Evaluate(OsvEntry entry, AdvisoryOrdering ordering)
    {
        var candidates = new HashSet<string>(StringComparer.Ordinal) { "0", "0.0.0" };
        foreach (var x in entry.Versions.Concat(OsvEvaluation.Bounds(entry)).Concat(Named)) candidates.UnionWith(Neighbours(x));
        foreach (var w in candidates.Order(StringComparer.Ordinal))
            if (Admits(w) && OsvEvaluation.Evaluate(entry, w, ordering).Verdict == EntryVerdict.Affected) return new() { Kind = DeclaredOverlapKind.Overlap, Witness = w };
        return new() { Kind = entry.Ranges.Count > 0 && entry.Ranges.All(x => x.Type == AdvisoryRangeType.Git) ? DeclaredOverlapKind.NotEvaluable : DeclaredOverlapKind.Unknown };
    }

    // The version, its release part and the next release at each position of its leading dotted numbers.
    private static IEnumerable<string> Neighbours(string version)
    {
        yield return version;
        var m = Regex.Match(version, @"^v?([0-9]+(?:\.[0-9]+)*)");
        if (!m.Success) yield break;
        var parts = m.Groups[1].Value.Split('.').Select(x => BigInteger.Parse(x, CultureInfo.InvariantCulture)).ToList();
        while (parts.Count < 3) parts.Add(0);
        yield return string.Join('.', parts);
        for (var i = 0; i < parts.Count; i++)
            yield return string.Join('.', parts.Select((x, j) => j < i ? x : j == i ? x + 1 : 0));
    }

    /// <summary>A node-semver range with npm's bounds; prereleases between them are admitted by ordering. Null when it does not parse.</summary>
    public static DeclaredConstraint? Npm(string constraint) =>
        SemVersionRange.TryParseNpm(constraint, includeAllPrerelease: true, out var range) ? new NpmConstraint(range) : null;

    /// <summary>
    /// A PEP 440 specifier set (<c>==</c>, <c>!=</c>, <c>&lt;=</c>, <c>&gt;=</c>, <c>&lt;</c>, <c>&gt;</c>, <c>~=</c>,
    /// <c>==V.*</c>, <c>!=V.*</c>); null for arbitrary equality (<c>===</c>), local labels and anything that does not parse.
    /// </summary>
    public static DeclaredConstraint? Pep440(string constraint) => Pep440Specifiers.Parse(constraint);

    /// <summary>
    /// The release series of a GitHub Actions major or minor tag without its <c>v</c> (<c>45</c>: every 45.x.y release;
    /// <c>45.2</c>: every 45.2.y release); null for other text.
    /// </summary>
    public static DeclaredConstraint? ActionSeries(string release) =>
        ActionReleaseVersion.Parse(release) is { Prerelease.Count: 0, Components.Count: 1 or 2 } series ? new ActionSeriesConstraint(series) : null;

    private sealed class NpmConstraint(SemVersionRange range) : DeclaredConstraint
    {
        public override VersionScheme Scheme => VersionSchemes.SemVer;

        public override bool Admits(string version) => SemVersion.TryParse(version, SemVersionStyles.Strict, out var v) && range.Contains(v);

        // With all prereleases included, each part of the range is a plain interval; a null start or end is unbounded. Semver
        // gives an exact version's part no prerelease flag, which a single version does not need.
        public override VersionSet? Versions => field ??= Of(range);

        private static VersionSet? Of(SemVersionRange range)
        {
            var domain = VersionDomain.Npm;
            List<VersionInterval> intervals = [];
            foreach (var part in range)
            {
                if (!part.IncludeAllPrerelease && !(part.Start is { } only && part.StartInclusive && part.EndInclusive && only.ComparePrecedenceTo(part.End) == 0)) return null;
                VersionBound? start = null, end = null;
                if (part.Start is { } s && (start = domain.Version(s.ToString())) is null || part.End is { } e && (end = domain.Version(e.ToString())) is null)
                    return null;
                intervals.Add(new(start, part.StartInclusive, end, part.EndInclusive));
            }
            return VersionSet.Of(domain, intervals);
        }
    }

    private sealed class ActionSeriesConstraint(ActionReleaseVersion series) : DeclaredConstraint
    {
        public override VersionScheme Scheme => VersionSchemes.ActionRelease;

        public override bool Admits(string version) => ActionReleaseVersion.Parse(version) is { Prerelease.Count: 0 } v
            && series.Components.Select((x, i) => x == (i < v.Components.Count ? v.Components[i] : 0)).All(x => x);

        protected override IEnumerable<string> Named => [string.Join('.', series.Components)];
    }
}

public enum DeclaredOverlapKind { Overlap, Unknown, NotEvaluable }

/// <summary>The relation of a declaration to an entry, with the witness version of an overlap.</summary>
public readonly record struct DeclaredOverlap
{
    public required DeclaredOverlapKind Kind { get; init; }
    public string? Witness { get; init; }
}

/// <summary>PEP 440 version specifiers, which name no local labels and ignore a candidate's; prereleases are admitted by ordering.</summary>
internal sealed partial class Pep440Specifiers : DeclaredConstraint
{
    [GeneratedRegex(@"^\s*(~=|==|!=|<=|>=|<|>)\s*([^\s*,]+?)(\.\*)?\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex Clause();

    private readonly record struct Specifier
    {
        public required string Op { get; init; }
        public required Pep440Version Version { get; init; }
        public required string Text { get; init; }
        public required bool Prefix { get; init; }
    }

    private readonly Specifier[] specifiers;

    private Pep440Specifiers(Specifier[] specifiers) => this.specifiers = specifiers;

    public static Pep440Specifiers? Parse(string text)
    {
        if (text.Trim().Length == 0) return new([]);
        List<Specifier> result = [];
        foreach (var clause in text.Split(','))
        {
            var m = Clause().Match(clause);
            if (!m.Success || Pep440Version.Parse(m.Groups[2].Value) is not { Local: null } version) return null;
            var prefix = m.Groups[3].Success;
            var op = m.Groups[1].Value;
            // A prefix names release components only, and only equality operators take one; ~= needs two components.
            if (prefix && (op is not ("==" or "!=") || version.PreLetter is not null || version.Post is not null || version.Dev is not null)
                || op == "~=" && version.Release.Count < 2) return null;
            result.Add(new() { Op = op, Version = version, Text = m.Groups[2].Value, Prefix = prefix });
        }
        return new([.. result]);
    }

    public override VersionScheme Scheme => VersionSchemes.Pep440;

    public override bool Admits(string version) =>
        Pep440Version.Parse(version) is { } v && specifiers.All(s => Admits(s, v));

    /// <summary>
    /// The intersection of the clauses' sets. <c>==V.*</c> is the releases from <c>V.dev0</c> up to the next release's
    /// <c>.dev0</c>, <c>~=V</c> runs from V up to the <c>.dev0</c> after its prefix, and <c>&gt;V</c> starts after every
    /// post-release of V's release, or at V when V is a post-release. <c>&gt;V</c> with V a prerelease or development
    /// release excludes the post-releases of every later prerelease of its release, which no finite set of intervals
    /// holds, so the specifier set has no set.
    /// </summary>
    public override VersionSet? Versions => field ??= Of(specifiers);

    private static VersionSet? Of(Specifier[] specifiers)
    {
        var domain = VersionDomain.Pep440;
        var set = VersionSet.All(domain);
        foreach (var s in specifiers)
        {
            var v = s.Version;
            var at = domain.Version(s.Text)!;
            VersionBound Dev0(IReadOnlyList<BigInteger> release) => domain.Version(VersionDomain.Text(v.Epoch, release) + ".dev0")!;
            IReadOnlyList<BigInteger> Next(IReadOnlyList<BigInteger> release) => [.. release.Take(release.Count - 1), release[^1] + 1];
            VersionInterval[]? clause = (s.Op, s.Prefix) switch
            {
                ("==", false) => [VersionInterval.Point(at)],
                ("!=", false) => [new(null, false, at, false), new(at, false, null, false)],
                ("==", true) => [new(Dev0(v.Release), true, Dev0(Next(v.Release)), false)],
                ("!=", true) => [new(null, false, Dev0(v.Release), false), new(Dev0(Next(v.Release)), true, null, false)],
                (">=", _) => [new(at, true, null, false)],
                ("<=", _) => [new(null, false, at, true)],
                ("<", _) => [new(null, false, at, false)],
                (">", _) when v.Post is not null => [new(at, false, null, false)],
                (">", _) when v.PreLetter is null && v.Dev is null => [new(VersionDomain.AfterRelease(v.Epoch, v.Release), false, null, false)],
                ("~=", _) => [new(at, true, Dev0(Next([.. v.Release.Take(v.Release.Count - 1)])), false)],
                _ => null
            };
            if (clause is null) return null;
            set = set.Intersect(VersionSet.Of(domain, clause));
        }
        return set;
    }

    private static bool Admits(Specifier s, Pep440Version v)
    {
        var c = v.CompareAsCandidate(s.Version);
        return s.Op switch
        {
            "==" => s.Prefix ? PrefixMatch(v, s.Version.Epoch, s.Version.Release) : c == 0,
            "!=" => !(s.Prefix ? PrefixMatch(v, s.Version.Epoch, s.Version.Release) : c == 0),
            ">=" => c >= 0,
            "<=" => c <= 0,
            "<" => c < 0,
            // >V excludes post-releases of V unless V is one.
            ">" => c > 0 && !(s.Version.Post is null && v.Post is not null && SameRelease(v, s.Version)),
            "~=" => c >= 0 && PrefixMatch(v, s.Version.Epoch, s.Version.Release.Take(s.Version.Release.Count - 1).ToArray()),
            _ => false
        };
    }

    private static bool SameRelease(Pep440Version x, Pep440Version y) =>
        PrefixMatch(x, y.Epoch, y.Release) && PrefixMatch(y, x.Epoch, x.Release);

    // The candidate's release, padded with zeros, starts with the prefix.
    private static bool PrefixMatch(Pep440Version v, BigInteger epoch, IReadOnlyList<BigInteger> prefix) =>
        v.Epoch == epoch && prefix.Select((x, i) => x == (i < v.Release.Count ? v.Release[i] : 0)).All(x => x);
}
