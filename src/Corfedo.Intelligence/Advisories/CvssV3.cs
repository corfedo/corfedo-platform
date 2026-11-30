using Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Advisories;

/// <summary>
/// CVSS v3.0 and v3.1 base scores. Both versions share the base equations and weights; v3.1 defines Roundup precisely
/// (specification Appendix A), and that definition is used for both. Metrics may appear in any order, each at most once;
/// the eight base metrics are required and temporal and environmental metrics are validated but do not change the base
/// score. Other CVSS versions are not scored.
/// </summary>
public static class CvssV3
{
    private static readonly Dictionary<string, string[]> OptionalMetrics = new(StringComparer.Ordinal)
    {
        ["E"] = ["X", "U", "P", "F", "H"], ["RL"] = ["X", "O", "T", "W", "U"], ["RC"] = ["X", "U", "R", "C"],
        ["CR"] = ["X", "L", "M", "H"], ["IR"] = ["X", "L", "M", "H"], ["AR"] = ["X", "L", "M", "H"],
        ["MAV"] = ["X", "N", "A", "L", "P"], ["MAC"] = ["X", "L", "H"], ["MPR"] = ["X", "N", "L", "H"], ["MUI"] = ["X", "N", "R"],
        ["MS"] = ["X", "U", "C"], ["MC"] = ["X", "N", "L", "H"], ["MI"] = ["X", "N", "L", "H"], ["MA"] = ["X", "N", "L", "H"]
    };

    /// <summary>The base score in tenths (0–100), or null when the vector is not a valid CVSS v3.0 or v3.1 vector.</summary>
    public static int? BaseScoreTenths(string vector)
    {
        var parts = vector.Split('/');
        if (parts[0] is not ("CVSS:3.0" or "CVSS:3.1")) return null;
        var metrics = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in parts.AsSpan(1))
        {
            var colon = part.IndexOf(':');
            if (colon <= 0 || !metrics.TryAdd(part[..colon], part[(colon + 1)..])) return null;
        }
        foreach (var (name, value) in metrics)
            if (OptionalMetrics.TryGetValue(name, out var allowed) ? !allowed.Contains(value) : !IsBaseMetric(name)) return null;
        if (!metrics.TryGetValue("S", out var scope) || scope is not ("U" or "C")) return null;
        var changed = scope == "C";
        double? av = Get(metrics, "AV") switch { "N" => 0.85, "A" => 0.62, "L" => 0.55, "P" => 0.2, _ => null };
        double? ac = Get(metrics, "AC") switch { "L" => 0.77, "H" => 0.44, _ => null };
        double? pr = Get(metrics, "PR") switch { "N" => 0.85, "L" => changed ? 0.68 : 0.62, "H" => changed ? 0.5 : 0.27, _ => null };
        double? ui = Get(metrics, "UI") switch { "N" => 0.85, "R" => 0.62, _ => null };
        double? c = Impact(Get(metrics, "C")), i = Impact(Get(metrics, "I")), a = Impact(Get(metrics, "A"));
        if (av is null || ac is null || pr is null || ui is null || c is null || i is null || a is null) return null;

        var iss = 1 - (1 - c.Value) * (1 - i.Value) * (1 - a.Value);
        var impact = changed ? 7.52 * (iss - 0.029) - 3.25 * Math.Pow(iss - 0.02, 15) : 6.42 * iss;
        if (impact <= 0) return 0;
        var exploitability = 8.22 * av.Value * ac.Value * pr.Value * ui.Value;
        return RoundupTenths(Math.Min(changed ? 1.08 * (impact + exploitability) : impact + exploitability, 10));
    }

    /// <summary>Qualitative rating of a base score (specification table 14).</summary>
    public static CvssRating Rating(int tenths) => tenths switch
    {
        0 => CvssRating.None, < 40 => CvssRating.Low, < 70 => CvssRating.Medium, < 90 => CvssRating.High, _ => CvssRating.Critical
    };

    // Roundup: the smallest one-decimal value at or above the input, computed on integers to avoid floating-point error.
    private static int RoundupTenths(double value)
    {
        var scaled = (long)Math.Round(value * 100_000, MidpointRounding.AwayFromZero);
        return (int)(scaled % 10_000 == 0 ? scaled / 10_000 : scaled / 10_000 + 1);
    }

    private static bool IsBaseMetric(string name) => name is "AV" or "AC" or "PR" or "UI" or "S" or "C" or "I" or "A";
    private static string? Get(Dictionary<string, string> metrics, string name) => metrics.GetValueOrDefault(name);
    private static double? Impact(string? value) => value switch { "H" => 0.56, "L" => 0.22, "N" => 0.0, _ => null };
}
