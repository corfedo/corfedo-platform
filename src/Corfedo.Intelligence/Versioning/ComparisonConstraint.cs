using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace Corfedo.Intelligence.Versioning;

/// <summary>
/// The range operators an ecosystem adds to the comparison grammar, each with that ecosystem's meaning: Cargo's <c>^</c> and
/// <c>~</c>, Composer's <c>^</c> and <c>~</c>, Pub's <c>^</c>, and the pessimistic <c>~&gt;</c> of RubyGems and Hex.
/// </summary>
public enum RangeOperators { None, Cargo, Composer, Pub, Pessimistic }

public abstract partial class DeclaredConstraint
{
    /// <summary>
    /// A comparison constraint over a version scheme: alternatives joined by <c>||</c>, each clauses joined by <c>,</c>; a clause
    /// is a version (exact), a version after <c>= != &gt; &gt;= &lt; &lt;=</c>, a series <c>V.*</c> after nothing, <c>=</c> or
    /// <c>!=</c>, or a range operator of <paramref name="operators"/>. Whitespace around operators and separators is ignored. Null
    /// when the text does not parse; <paramref name="partial"/> then names an exact version the scheme reads only as a series
    /// prefix (<c>1.2</c> under SemVer).
    /// </summary>
    public static DeclaredConstraint? Comparison(VersionScheme scheme, string text, RangeOperators operators, out string? partial) =>
        ComparisonConstraint.Parse(scheme, text, operators, out partial);

    /// <summary>
    /// Bracket intervals as Maven and NuGet write them: <c>[a,b]</c>, <c>(a,b)</c>, half-open mixes, an open bound
    /// (<c>(,1.0]</c>) or <c>[a]</c>, several separated by commas meaning any of them; null otherwise.
    /// </summary>
    public static DeclaredConstraint? Interval(VersionScheme scheme, string text) => ComparisonConstraint.ParseIntervals(scheme, text);
}

/// <summary>
/// Versions a comparison constraint admits by the scheme's ordering alone, each compared with a bound as a candidate (PEP 440 ignores
/// a local label the bound does not name): exact means equal under the comparer, bounds admit prereleases like any other version,
/// and a series admits the versions whose leading numeric components start with its own.
/// </summary>
internal sealed partial class ComparisonConstraint : DeclaredConstraint
{
    // A version token starts with a digit, optionally after v, and holds no grammar characters.
    [GeneratedRegex(@"^v?[0-9][^\s<>=,|*^~\[\]()]*$", RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    [GeneratedRegex(@"^(>=|<=|!=|~>|>|<|=|\^|~)?\s*(.*)$", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex ClauseText();

    // One to two numeric components: a version prefix SemVer-like schemes do not parse.
    [GeneratedRegex(@"^v?[0-9]+(\.[0-9]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex Short();

    [GeneratedRegex(@"^v?([0-9]+(?:\.[0-9]+)*)", RegexOptions.CultureInvariant)]
    private static partial Regex Leading();

    private enum Op { Equal, NotEqual, Greater, GreaterOrEqual, Less, LessOrEqual }

    private abstract record Clause;

    private sealed record Bound : Clause
    {
        public required Op Op { get; init; }
        public required object Version { get; init; }
        // The leading dotted numbers of the version as written.
        public required BigInteger[] Numbers { get; init; }
    }

    private sealed record Series : Clause
    {
        public required BigInteger[] Prefix { get; init; }
        public bool Negated { get; init; }
    }

    private readonly VersionScheme scheme;
    private readonly Clause[][] alternatives;

    private ComparisonConstraint(VersionScheme scheme, Clause[][] alternatives)
    {
        this.scheme = scheme;
        this.alternatives = alternatives;
    }

    public override VersionScheme Scheme => scheme;

    public override bool Admits(string version) =>
        scheme.Parse(version) is { } parsed && alternatives.Any(x => x.All(c => Admits(c, parsed, version)));

    private bool Admits(Clause clause, object version, string text)
    {
        if (clause is Series series)
        {
            var m = Leading().Match(text);
            var inSeries = m.Success && Components(m.Groups[1].Value) is var components
                && series.Prefix.Select((x, i) => x == (i < components.Length ? components[i] : 0)).All(x => x);
            return inSeries != series.Negated;
        }
        var bound = (Bound)clause;
        var c = Math.Sign(scheme.CompareCandidate(version, bound.Version));
        return bound.Op switch
        {
            Op.Equal => c == 0, Op.NotEqual => c != 0, Op.Greater => c > 0, Op.GreaterOrEqual => c >= 0, Op.Less => c < 0, _ => c <= 0
        };
    }

    /// <summary>
    /// Whether every release of a series satisfies the constraint (true), none does (false), or some do (null). The series holds the
    /// versions of dotted numbers without a prerelease whose leading numbers are <paramref name="prefix"/>, missing numbers counting
    /// as 0. Between two consecutive critical numbers (the bounds' numbers, the start and end of the series and of each <c>V.*</c>
    /// clause) every release satisfies the constraint alike, so each critical number and the release just above it decide it.
    /// </summary>
    public override bool? AdmitsSeries(IReadOnlyList<BigInteger> prefix)
    {
        List<BigInteger[]> critical = [[.. prefix], Next(prefix)];
        foreach (var clause in alternatives.SelectMany(x => x))
        {
            if (clause is Bound bound) critical.Add(bound.Numbers);
            else if (clause is Series series) critical.AddRange([series.Prefix, Next(series.Prefix)]);
        }
        // One number deeper than any critical number lies above it and below every greater critical number.
        var depth = critical.Max(x => x.Length) + 1;
        var candidates = critical.SelectMany(x => new[] { x, [.. x, .. Enumerable.Repeat(BigInteger.Zero, depth - x.Length - 1), BigInteger.One] })
            .Where(x => StartsWith(x, prefix)).Select(x => string.Join('.', x)).Distinct().ToArray();
        var admitted = candidates.Select(Admits).Distinct().ToArray();
        return admitted is [var all] ? all : null;
    }

    private static BigInteger[] Next(IReadOnlyList<BigInteger> numbers) => [.. numbers.Take(numbers.Count - 1), numbers[^1] + 1];

    private static bool StartsWith(BigInteger[] numbers, IReadOnlyList<BigInteger> prefix) =>
        prefix.Select((x, i) => x == (i < numbers.Length ? numbers[i] : 0)).All(x => x);

    public static ComparisonConstraint? Parse(VersionScheme scheme, string text, RangeOperators operators, out string? partial)
    {
        partial = null;
        List<Clause[]> alternatives = [];
        foreach (var alternative in text.Split("||"))
        {
            List<Clause> clauses = [];
            foreach (var raw in alternative.Split(','))
            {
                var m = ClauseText().Match(raw.Trim());
                var op = m.Groups[1].Value;
                var operand = m.Groups[2].Value;
                if (!Clauses(scheme, op, operand, operators, clauses, ref partial)) return null;
            }
            alternatives.Add([.. clauses]);
        }
        partial = null;
        return new(scheme, [.. alternatives]);
    }

    private static bool Clauses(VersionScheme scheme, string op, string operand, RangeOperators operators, List<Clause> clauses, ref string? partial)
    {
        if (operand.EndsWith(".*", StringComparison.Ordinal))
        {
            if (op is not ("" or "=" or "!=") || Prefix(operand[..^2]) is not { } prefix) return false;
            clauses.Add(new Series { Prefix = prefix, Negated = op == "!=" });
            return true;
        }

        if (!Token().IsMatch(operand)) return false;
        switch (op)
        {
            case "" or "=" or "!=":
                if (scheme.Parse(operand) is not { } exact)
                {
                    if (Short().IsMatch(operand) && Padded(scheme, operand) is not null) partial ??= operand;
                    return false;
                }

                clauses.Add(Of(op == "!=" ? Op.NotEqual : Op.Equal, exact, operand));
                return true;
            case ">" or ">=" or "<" or "<=":
                if ((scheme.Parse(operand) ?? Padded(scheme, operand)) is not { } bound) return false;
                clauses.Add(Of(op switch { ">" => Op.Greater, ">=" => Op.GreaterOrEqual, "<" => Op.Less, _ => Op.LessOrEqual }, bound, operand));
                return true;
        }

        // A range operator: the operand as the lowest version and a series as the upper limit.
        var length = (op, operators) switch
        {
            ("^", RangeOperators.Cargo or RangeOperators.Composer) => -1,
            ("^", RangeOperators.Pub) => -2,
            ("~", RangeOperators.Cargo) => 2,
            ("~", RangeOperators.Composer) or ("~>", RangeOperators.Pessimistic) => 0,
            _ => (int?)null
        };
        if (length is null || Leading().Match(operand) is not { Success: true } leading
            || (scheme.Parse(operand) ?? Padded(scheme, operand)) is not { } lowest) return false;
        var components = Components(leading.Groups[1].Value);
        var kept = length switch
        {
            // Up to and including the first nonzero component (Cargo and Composer carets).
            -1 => Array.FindIndex(components, x => !x.IsZero) is var i and >= 0 ? i + 1 : components.Length,
            // The major version, or major and minor below 1.0 (Pub's caret).
            -2 => components[0].IsZero && components.Length > 1 ? 2 : 1,
            // Major and minor, or the major alone (Cargo's tilde).
            2 => Math.Min(2, components.Length),
            // Every component but the last, at least one.
            _ => Math.Max(1, components.Length - 1)
        };
        clauses.Add(Of(Op.GreaterOrEqual, lowest, operand));
        clauses.Add(new Series { Prefix = components[..kept] });
        return true;
    }

    public static ComparisonConstraint? ParseIntervals(VersionScheme scheme, string text)
    {
        var rest = text.Trim();
        List<Clause[]> alternatives = [];
        while (rest.Length > 0)
        {
            if (alternatives.Count > 0)
            {
                if (rest[0] != ',') return null;
                rest = rest[1..].TrimStart();
            }

            if (rest.Length == 0 || rest[0] is not ('[' or '(')) return null;
            var close = rest.IndexOfAny([']', ')']);
            if (close < 0) return null;
            var parts = rest[1..close].Split(',');
            bool lowerInclusive = rest[0] == '[', upperInclusive = rest[close] == ']';
            rest = rest[(close + 1)..].TrimStart();
            List<Clause> clauses = [];
            if (parts.Length == 1)
            {
                if (!lowerInclusive || !upperInclusive || Version(scheme, parts[0]) is not { } exact) return null;
                clauses.Add(Of(Op.Equal, exact, parts[0]));
            }
            else if (parts.Length == 2)
            {
                var (lower, upper) = (parts[0].Trim(), parts[1].Trim());
                if (lower.Length == 0 && upper.Length == 0) return null;
                if (lower.Length > 0)
                {
                    if (Version(scheme, lower) is not { } v) return null;
                    clauses.Add(Of(lowerInclusive ? Op.GreaterOrEqual : Op.Greater, v, lower));
                }

                if (upper.Length > 0)
                {
                    if (Version(scheme, upper) is not { } v) return null;
                    clauses.Add(Of(upperInclusive ? Op.LessOrEqual : Op.Less, v, upper));
                }
            }
            else return null;
            alternatives.Add([.. clauses]);
        }

        return alternatives.Count > 0 ? new(scheme, [.. alternatives]) : null;
    }

    // A version token always starts with its leading numbers.
    private static Bound Of(Op op, object version, string operand) =>
        new() { Op = op, Version = version, Numbers = Components(Leading().Match(operand.Trim()).Groups[1].Value) };

    private static object? Version(VersionScheme scheme, string text) => Token().IsMatch(text.Trim()) ? scheme.Parse(text.Trim()) : null;

    // A prefix of one or two numeric components, padded with zeros to three, as the scheme reads it.
    private static object? Padded(VersionScheme scheme, string operand)
    {
        if (!Short().IsMatch(operand)) return null;
        var padded = operand;
        for (var dots = operand.Count(x => x == '.'); dots < 2; dots++) padded += ".0";
        return scheme.Parse(padded);
    }

    private static BigInteger[]? Prefix(string text) =>
        Leading().Match(text) is { Success: true } m && m.Length == text.Length ? Components(m.Groups[1].Value) : null;

    private static BigInteger[] Components(string text) => [.. text.Split('.').Select(x => BigInteger.Parse(x, CultureInfo.InvariantCulture))];
}
