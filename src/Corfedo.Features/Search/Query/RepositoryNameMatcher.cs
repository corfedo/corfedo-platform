using System.Text;
using System.Text.RegularExpressions;
using Corfedo.Contracts.Execution;
using Corfedo.Features.Repositories.Names;

namespace Corfedo.Features.Search.Query;

/// <summary>
/// Matches a repo: pattern against canonical names. An anchored escaped ASCII literal compares ASCII names case-insensitively
/// without a regex; ordinal and regex case folding agree only on ASCII (they differ on the Kelvin sign and final sigma), so
/// non-ASCII names use the pattern's regex, compiled on first use. Regex <c>$</c> also matches before a final newline, which
/// the literal comparison need not replicate because canonical repository names never contain control characters.
/// </summary>
internal sealed class RepositoryNameMatcher
{
    private readonly string? _literal;
    private readonly string? _pattern;
    private Regex? _regex;
    internal RepositoryNameMatcher(string literal, string pattern)
    {
        _literal = literal;
        _pattern = pattern;
    }
    internal RepositoryNameMatcher(Regex regex) => _regex = regex;
    internal bool IsLiteral => _literal is not null;

    // Query regexes run on the platform in linear time; backreferences and lookaround are rejected, as in the engine's dialect.
    internal static RepositoryNameMatcher CompileMatcher(string pattern)
    {
        if (string.IsNullOrEmpty(pattern) || pattern.Length > 256 || pattern.Any(char.IsControl))
            throw Invalid("Repository regular expressions require 1–256 characters without control characters.");
        if (AnchoredLiteral(pattern) is { } literal && Ascii.IsValid(literal)) return new(literal, pattern);
        return new(Compile(pattern));
    }

    internal static Regex Compile(string pattern)
    {
        try
        {
            return new(pattern, RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            throw Invalid("Invalid repository regular expression; backreferences and lookaround are not supported.");
        }
    }

    // The text of ^literal$ when every regex metacharacter between the anchors is escaped, as the UI writes scope filters; otherwise null.
    private static string? AnchoredLiteral(string pattern)
    {
        const string special = "\\.^$|?*+()[]{}", escapable = special + "/-# ";
        if (pattern.Length < 2 || pattern[0] != '^' || pattern[^1] != '$') return null;
        var text = new StringBuilder(pattern.Length - 2);
        for (var index = 1; index < pattern.Length - 1; index++)
        {
            var value = pattern[index];
            if (value == '\\')
            {
                if (++index == pattern.Length - 1 || !escapable.Contains(pattern[index], StringComparison.Ordinal)) return null;
                value = pattern[index];
            }
            else if (special.Contains(value, StringComparison.Ordinal)) return null;
            text.Append(value);
        }
        return text.ToString();
    }

    internal static bool Matches(Regex regex, string value, ref long remaining)
    {
        RepositoryGlob.Spend(ref remaining, value.Length);
        return regex.IsMatch(value);
    }

    public bool Matches(string name, ref long remaining)
    {
        if (_literal is null || !Ascii.IsValid(name))
            return Matches(_regex ??= Compile(_pattern!), name, ref remaining);
        RepositoryGlob.Spend(ref remaining, Math.Max(name.Length, _literal.Length));
        return name.Equals(_literal, StringComparison.OrdinalIgnoreCase);
    }

    private static OperationFailure Invalid(string message) => new(FailureCode.InvalidArgument, message);
}
