using System.Text;
using System.Text.RegularExpressions;

namespace Corfedo.Intelligence.Versioning;

/// <summary>
/// A Composer version ordered as Composer orders it: normalized like composer/semver's <c>VersionParser::normalize</c>
/// (an optional <c>v</c>, one to four numeric parts padded to four or a date version, a stability modifier with its number,
/// a <c>-dev</c> suffix; an <c>@stability</c> flag and build metadata dropped), then compared with PHP's
/// <c>version_compare</c>, where <c>dev</c> &lt; <c>alpha</c> &lt; <c>beta</c> &lt; <c>RC</c> &lt; a release &lt;
/// <c>patch</c>. Branches (<c>dev-main</c>, <c>1.x-dev</c>) and other text do not parse.
/// </summary>
public sealed partial class ComposerVersion : IComparable<ComposerVersion>
{
    private const string Modifier = @"[._-]?(?:(stable|beta|b|RC|alpha|a|patch|pl|p)((?:[.-]?\d+)*)?)?([.-]?dev)?";

    [GeneratedRegex(@"^v?(\d{1,5})(\.\d+)?(\.\d+)?(\.\d+)?" + Modifier + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Classical();

    [GeneratedRegex(@"^v?(\d{4}(?:[.:-]?\d{2}){1,6}(?:[.:-]?\d{1,3}){0,2})" + Modifier + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Date();

    [GeneratedRegex(@"@(?:stable|RC|beta|alpha|dev)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StabilityFlag();

    [GeneratedRegex(@"^([^,\s+]+)\+\S+$", RegexOptions.CultureInvariant)]
    private static partial Regex BuildMetadata();

    [GeneratedRegex(@"\D", RegexOptions.CultureInvariant)]
    private static partial Regex NotDigit();

    private ComposerVersion(string normalized) => Normalized = normalized;

    /// <summary>The version as composer/semver normalizes it, such as <c>2.4.5.0-patch1</c>.</summary>
    public string Normalized { get; }

    public static ComposerVersion? Parse(string text)
    {
        var version = text.Trim();
        if (StabilityFlag().Match(version) is { Success: true } flag) version = version[..flag.Index];
        if (version.StartsWith("dev-", StringComparison.OrdinalIgnoreCase) || version is "master" or "trunk" or "default") return null;
        if (BuildMetadata().Match(version) is { Success: true } build) version = build.Groups[1].Value;

        if (Classical().Match(version) is { Success: true } classical)
            return new(Modified(classical.Groups[1].Value + Part(classical.Groups[2]) + Part(classical.Groups[3]) + Part(classical.Groups[4]),
                classical, 5));
        if (Date().Match(version) is { Success: true } date)
            return new(Modified(NotDigit().Replace(date.Groups[1].Value, "."), date, 2));
        return null;
    }

    private static string Part(Group group) => group.Success && group.Value.Length > 0 ? group.Value : ".0";

    // The stability modifier as composer/semver appends it: "stable" adds nothing; a, b, p and pl expand; the number follows
    // without its separator; a dev suffix comes last.
    private static string Modified(string version, Match match, int index)
    {
        var stability = match.Groups[index];
        if (stability.Success && stability.Value.Length > 0)
        {
            if (stability.Value == "stable") return version;
            var number = match.Groups[index + 1];
            version += "-" + Expand(stability.Value) + (number.Success ? number.Value.TrimStart('.', '-') : "");
        }
        if (match.Groups[index + 2] is { Success: true, Length: > 0 }) version += "-dev";
        return version;
    }

    private static string Expand(string stability) => stability.ToLowerInvariant() switch
    {
        "a" => "alpha",
        "b" => "beta",
        "p" or "pl" => "patch",
        "rc" => "RC",
        var other => other
    };

    public int CompareTo(ComposerVersion? other) => other is null ? 1 : PhpVersionCompare(Normalized, other.Normalized);

    // PHP's version_compare: both versions are canonicalized ('-', '_' and '+' become '.', and a '.' separates digit runs from
    // other runs), then compared part by part: numbers numerically, names by their special form, a number as "#" against a
    // name. When one version runs out, the longer one is greater if its next part is a number, otherwise its next part is
    // compared with "#".
    internal static int PhpVersionCompare(string x, string y)
    {
        if (x.Length == 0 || y.Length == 0) return x.Length == 0 && y.Length == 0 ? 0 : x.Length == 0 ? -1 : 1;
        var a = x[0] == '#' ? x : Canonical(x);
        var b = y[0] == '#' ? y : Canonical(y);
        int p1 = 0, p2 = 0, compare = 0;
        int? n1 = 0, n2 = 0;
        while (p1 < a.Length && p2 < b.Length && n1 is not null && n2 is not null)
        {
            n1 = a.IndexOf('.', p1) is var i1 and >= 0 ? i1 : null;
            n2 = b.IndexOf('.', p2) is var i2 and >= 0 ? i2 : null;
            var s1 = a[p1..(n1 ?? a.Length)];
            var s2 = b[p2..(n2 ?? b.Length)];
            compare = (Digit(s1), Digit(s2)) switch
            {
                (true, true) => Math.Sign(Number(s1).CompareTo(Number(s2))),
                (false, false) => SpecialForms(s1, s2),
                (true, false) => SpecialForms("#N#", s2),
                (false, true) => SpecialForms(s1, "#N#")
            };
            if (compare != 0) break;
            if (n1 is { } next1) p1 = next1 + 1;
            if (n2 is { } next2) p2 = next2 + 1;
        }
        if (compare == 0)
        {
            if (n1 is not null) compare = Digit(a[p1..]) ? 1 : PhpVersionCompare(a[p1..], "#N#");
            else if (n2 is not null) compare = Digit(b[p2..]) ? -1 : PhpVersionCompare("#N#", b[p2..]);
        }
        return compare;
    }

    private static bool Digit(string part) => part.Length > 0 && char.IsAsciiDigit(part[0]);

    // strtol: the leading digits, saturating like a 64-bit long.
    private static long Number(string part)
    {
        long value = 0;
        foreach (var c in part)
        {
            if (!char.IsAsciiDigit(c)) break;
            value = value > (long.MaxValue - (c - '0')) / 10 ? long.MaxValue : value * 10 + (c - '0');
        }
        return value;
    }

    private static readonly (string Name, int Order)[] Forms =
        [("dev", 0), ("alpha", 1), ("a", 1), ("beta", 2), ("b", 2), ("RC", 3), ("rc", 3), ("#", 4), ("pl", 5), ("p", 5)];

    // A form ranks by the first special name it starts with; any other form ranks below "dev".
    private static int SpecialForms(string x, string y)
    {
        static int Order(string form)
        {
            foreach (var (name, order) in Forms)
                if (form.StartsWith(name, StringComparison.Ordinal)) return order;
            return -1;
        }
        return Math.Sign(Order(x) - Order(y));
    }

    private static string Canonical(string version)
    {
        var result = new StringBuilder(version.Length * 2);
        var previous = version[0];
        result.Append(previous);
        foreach (var c in version.AsSpan(1))
        {
            var dot = result[^1] == '.';
            if (c is '-' or '_' or '+')
            {
                if (!dot) result.Append('.');
            }
            else if ((NonDigit(previous) && IsDigit(c)) || (IsDigit(previous) && NonDigit(c)))
            {
                if (!dot) result.Append('.');
                result.Append(c);
            }
            else if (!char.IsAsciiLetterOrDigit(c))
            {
                if (!dot) result.Append('.');
            }
            else result.Append(c);
            previous = c;
        }
        return result.ToString();

        static bool IsDigit(char c) => char.IsAsciiDigit(c);
        static bool NonDigit(char c) => !char.IsAsciiDigit(c) && c != '.';
    }
}
