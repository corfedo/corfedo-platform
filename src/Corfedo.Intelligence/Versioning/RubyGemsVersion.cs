using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace Corfedo.Intelligence.Versioning;

/// <summary>
/// A RubyGems version ordered like <c>Gem::Version</c>: a dash starts a prerelease (<c>1.0-beta</c> is
/// <c>1.0.pre.beta</c>); segments are runs of digits or letters; trailing zeros are dropped from the numeric part and
/// from the part after the first letter segment; a letter segment ranks below a numeric one. Letter segments compare
/// ordinally, case included.
/// </summary>
public sealed partial class RubyGemsVersion : IComparable<RubyGemsVersion>
{
    [GeneratedRegex(@"^\s*[0-9]+(\.[0-9a-zA-Z]+)*(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex Valid();

    [GeneratedRegex("[0-9]+|[a-zA-Z]+", RegexOptions.CultureInvariant)]
    private static partial Regex Segment();

    private readonly object[] segments;

    private RubyGemsVersion(object[] segments) => this.segments = segments;

    public static RubyGemsVersion? Parse(string text)
    {
        if (!Valid().IsMatch(text)) return null;
        List<object> all = [.. Segment().Matches(text.Trim().Replace("-", ".pre.", StringComparison.Ordinal))
            .Select(m => char.IsAsciiDigit(m.Value[0]) ? (object)BigInteger.Parse(m.Value, CultureInfo.InvariantCulture) : m.Value)];
        var letters = all.FindIndex(x => x is string);
        var numeric = letters < 0 ? all : all[..letters];
        var rest = letters < 0 ? [] : all[letters..];
        return new([.. WithoutTrailingZeros(numeric), .. WithoutTrailingZeros(rest)]);
    }

    private static IEnumerable<object> WithoutTrailingZeros(List<object> part)
    {
        var end = part.Count;
        while (end > 0 && part[end - 1] is BigInteger n && n.IsZero) end--;
        return part.Take(end);
    }

    public int CompareTo(RubyGemsVersion? other)
    {
        if (other is null) return 1;
        for (var i = 0; i < Math.Max(segments.Length, other.segments.Length); i++)
        {
            var x = i < segments.Length ? segments[i] : BigInteger.Zero;
            var y = i < other.segments.Length ? other.segments[i] : BigInteger.Zero;
            var c = (x, y) switch
            {
                (BigInteger a, BigInteger b) => a.CompareTo(b),
                (string a, string b) => string.CompareOrdinal(a, b),
                (string, _) => -1,
                _ => 1
            };
            if (c != 0) return c;
        }
        return 0;
    }

}
