namespace Corfedo.Intelligence.Versioning;

/// <summary>
/// A SemVer 2.0 version, parsed strictly: three numeric components without leading zeros, an optional prerelease and
/// optional build metadata, which precedence ignores. Numbers of any length are kept as digit strings.
/// </summary>
public sealed class StrictSemVer : IComparable<StrictSemVer>
{
    private StrictSemVer(string major, string minor, string patch, string[] prerelease)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        Prerelease = prerelease;
    }

    public string Major { get; }
    public string Minor { get; }
    public string Patch { get; }
    public IReadOnlyList<string> Prerelease { get; }

    public static StrictSemVer? Parse(string text)
    {
        var plus = text.IndexOf('+');
        if (plus >= 0 && !Identifiers(text[(plus + 1)..], numericRule: false, out _)) return null;
        var main = plus >= 0 ? text[..plus] : text;
        var dash = main.IndexOf('-');
        string[] prerelease = [];
        if (dash >= 0 && !Identifiers(main[(dash + 1)..], numericRule: true, out prerelease)) return null;
        var core = (dash >= 0 ? main[..dash] : main).Split('.');
        return core.Length == 3 && core.All(Numeric) ? new(core[0], core[1], core[2], prerelease) : null;
    }

    // Dot-separated non-empty identifiers of [0-9A-Za-z-]; prerelease numeric identifiers have no leading zeros.
    internal static bool Identifiers(string text, bool numericRule, out string[] identifiers)
    {
        identifiers = text.Split('.');
        foreach (var x in identifiers)
        {
            if (x.Length == 0 || !x.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) return false;
            if (numericRule && x.All(char.IsAsciiDigit) && !Numeric(x)) return false;
        }
        return true;
    }

    private static bool Numeric(string x) => x.Length > 0 && x.All(char.IsAsciiDigit) && (x.Length == 1 || x[0] != '0');

    // Digit strings without leading zeros order by length, then ordinally.
    internal static int CompareNumbers(string x, string y) => x.Length != y.Length ? x.Length.CompareTo(y.Length) : string.CompareOrdinal(x, y);

    public int CompareTo(StrictSemVer? other)
    {
        if (other is null) return 1;
        var c = CompareNumbers(Major, other.Major);
        if (c == 0) c = CompareNumbers(Minor, other.Minor);
        if (c == 0) c = CompareNumbers(Patch, other.Patch);
        return c != 0 ? c : ComparePrerelease(Prerelease, other.Prerelease);
    }

    /// <summary>
    /// SemVer §11: a version without prerelease ranks above one with it; identifiers compare numerically when both are
    /// numeric, numeric below alphanumeric, alphanumeric by ASCII; a shorter list of equal identifiers ranks lower.
    /// </summary>
    internal static int ComparePrerelease(IReadOnlyList<string> x, IReadOnlyList<string> y)
    {
        if (x.Count == 0 || y.Count == 0) return y.Count.CompareTo(x.Count);
        for (var i = 0; i < Math.Min(x.Count, y.Count); i++)
        {
            bool xn = x[i].All(char.IsAsciiDigit), yn = y[i].All(char.IsAsciiDigit);
            var c = xn && yn ? CompareNumbers(x[i], y[i]) : xn ? -1 : yn ? 1 : string.CompareOrdinal(x[i], y[i]);
            if (c != 0) return c;
        }
        return x.Count.CompareTo(y.Count);
    }

    public override string ToString() => $"{Major}.{Minor}.{Patch}" + (Prerelease.Count > 0 ? "-" + string.Join('.', Prerelease) : "");
}
