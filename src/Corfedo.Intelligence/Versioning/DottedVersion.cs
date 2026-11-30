using System.Globalization;
using System.Numerics;

namespace Corfedo.Intelligence.Versioning;

/// <summary>
/// A Haskell PVP version: dot-separated non-negative integers compared as lists, as Cabal's <c>Version</c> does, so a
/// shorter version that is a prefix of a longer one sorts first (<c>1.0</c> &lt; <c>1.0.0</c>).
/// </summary>
public sealed class DottedVersion : IComparable<DottedVersion>
{
    private readonly BigInteger[] components;

    private DottedVersion(BigInteger[] components) => this.components = components;

    public static DottedVersion? Parse(string text)
    {
        var parts = text.Trim().Split('.');
        return parts.All(x => x.Length > 0 && x.All(char.IsAsciiDigit))
            ? new([.. parts.Select(x => BigInteger.Parse(x, CultureInfo.InvariantCulture))])
            : null;
    }

    public int CompareTo(DottedVersion? other)
    {
        if (other is null) return 1;
        for (var i = 0; i < Math.Min(components.Length, other.components.Length); i++)
        {
            var c = components[i].CompareTo(other.components[i]);
            if (c != 0) return c;
        }
        return components.Length.CompareTo(other.components.Length);
    }
}
