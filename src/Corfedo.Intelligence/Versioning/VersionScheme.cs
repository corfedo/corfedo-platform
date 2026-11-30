using Corfedo.Data.Entities.Intelligence;
using NuGet.Versioning;

namespace Corfedo.Intelligence.Versioning;

/// <summary>
/// A version ordering. Parsing returns null for text the scheme does not accept, which callers report as invalid rather
/// than coercing.
/// </summary>
public abstract class VersionScheme
{
    public abstract string Name { get; }
    public abstract object? Parse(string text);
    public abstract int Compare(object x, object y);

    /// <summary>
    /// A candidate version against a bound when matching a constraint or an advisory range: <see cref="Compare"/>, except that
    /// PEP 440 ignores the candidate's local label unless the bound has one.
    /// </summary>
    public virtual int CompareCandidate(object candidate, object bound) => Compare(candidate, bound);

    /// <summary>The text an exact version without labels names the candidate by: the text itself, or PEP 440's without its local label.</summary>
    public virtual string Unlabelled(string version) => version;

    public bool TryCompare(string x, string y, out int sign)
    {
        sign = 0;
        if (Parse(x) is not { } a || Parse(y) is not { } b) return false;
        sign = Math.Sign(Compare(a, b));
        return true;
    }
}

internal sealed class VersionScheme<T>(string name, Func<string, T?> parse, Comparison<T> compare) : VersionScheme where T : class
{
    public override string Name => name;
    public override object? Parse(string text) => parse(text);
    public override int Compare(object x, object y) => compare((T)x, (T)y);
}

/// <summary>The version orderings, each parsing strictly.</summary>
public static class VersionSchemes
{
    public static VersionScheme SemVer { get; } = new VersionScheme<StrictSemVer>("semver", StrictSemVer.Parse, (x, y) => x.CompareTo(y));

    // Go module versions carry a leading 'v' that OSV bounds omit; pseudo-versions are prereleases and +incompatible is
    // build metadata.
    public static VersionScheme Go { get; } = new VersionScheme<StrictSemVer>("go", x => StrictSemVer.Parse(x.StartsWith('v') ? x[1..] : x),
        (x, y) => x.CompareTo(y));

    public static VersionScheme Pep440 { get; } = new Pep440Scheme();
    public static VersionScheme Maven { get; } = new VersionScheme<MavenVersion>("maven", MavenVersion.Parse, (x, y) => x.CompareTo(y));
    public static VersionScheme RubyGems { get; } = new VersionScheme<RubyGemsVersion>("rubygems", RubyGemsVersion.Parse, (x, y) => x.CompareTo(y));
    public static VersionScheme Composer { get; } = new VersionScheme<ComposerVersion>("composer", ComposerVersion.Parse, (x, y) => x.CompareTo(y));
    public static VersionScheme Dotted { get; } = new VersionScheme<DottedVersion>("dotted", DottedVersion.Parse, (x, y) => x.CompareTo(y));
    public static VersionScheme ActionRelease { get; } = new VersionScheme<ActionReleaseVersion>("action-release", ActionReleaseVersion.Parse,
        (x, y) => x.CompareTo(y));

    /// <summary>An order that reads version text through a normalisation first, such as a tag without its leading <c>v</c>.</summary>
    public static VersionScheme Reading(VersionScheme order, Func<string, string> text) => new TextScheme(order, text);

    private sealed class TextScheme(VersionScheme order, Func<string, string> text) : VersionScheme
    {
        public override string Name => order.Name;
        public override object? Parse(string version) => order.Parse(text(version));
        public override int Compare(object x, object y) => order.Compare(x, y);
        public override int CompareCandidate(object candidate, object bound) => order.CompareCandidate(candidate, bound);
        public override string Unlabelled(string version) => order.Unlabelled(version);
    }

    private sealed class Pep440Scheme : VersionScheme
    {
        public override string Name => "pep440";
        public override object? Parse(string text) => Pep440Version.Parse(text);
        public override int Compare(object x, object y) => ((Pep440Version)x).CompareTo((Pep440Version)y);
        public override int CompareCandidate(object candidate, object bound) => ((Pep440Version)candidate).CompareAsCandidate((Pep440Version)bound);
        public override string Unlabelled(string version) => Pep440Version.WithoutLocal(version);
    }

    // NuGet's own rules: four-part versions, case-insensitive prerelease labels, metadata ignored.
    public static VersionScheme NuGet { get; } = new VersionScheme<NuGetVersion>("nuget", x => NuGetVersion.TryParse(x, out var v) ? v : null,
        VersionComparer.Default.Compare);
}

/// <summary>
/// How one ecosystem's versions are evaluated against advisory entries: <c>SEMVER</c> ranges use SemVer 2.0 precedence
/// (with the ecosystem's version syntax), <c>ECOSYSTEM</c> ranges the ecosystem's own ordering, and <c>GIT</c> ranges hold
/// commits that are never compared. <see cref="VersionPrefix"/> is a prefix the ecosystem's versions carry and advisory
/// version lists may omit (Go's <c>v</c>); <see cref="ListedPrefix"/> is one advisory version lists may carry and the
/// compared versions omit (GitHub Actions tags such as <c>v0.1.21</c> against the release number <c>0.1.21</c>).
/// </summary>
public sealed record AdvisoryOrdering
{
    public required VersionScheme Ecosystem { get; init; }
    public VersionScheme Semver { get; init; } = VersionSchemes.SemVer;
    public string? VersionPrefix { get; init; }
    public string? ListedPrefix { get; init; }

    /// <summary>The ordering of a range type; null for <c>GIT</c>.</summary>
    public VersionScheme? For(AdvisoryRangeType type) => type switch
    {
        AdvisoryRangeType.Semver => Semver,
        AdvisoryRangeType.Ecosystem => Ecosystem,
        _ => null
    };

    /// <summary>
    /// Whether a version list names the version as written, the version without its labels (a PEP 440 local label), the version
    /// without <see cref="VersionPrefix"/>, or the version with a listed entry's <see cref="ListedPrefix"/> removed.
    /// </summary>
    public bool Lists(IReadOnlyList<string> versions, string version) => versions.Contains(version, StringComparer.Ordinal)
        || versions.Contains(Ecosystem.Unlabelled(version), StringComparer.Ordinal)
        || VersionPrefix is { } prefix && version.StartsWith(prefix, StringComparison.Ordinal) && versions.Contains(version[prefix.Length..], StringComparer.Ordinal)
        || ListedPrefix is { } listed && versions.Any(x => x.StartsWith(listed, StringComparison.Ordinal) && x.AsSpan(listed.Length).SequenceEqual(version));
}
