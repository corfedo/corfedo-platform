using System.Text;
using Corfedo.Contracts.Execution;

namespace Corfedo.Features.Repositories.Names;

/// <summary>
/// Whole-name repository globs: case-insensitive over Unicode scalars, <c>*</c> matches any characters including <c>/</c>,
/// <c>?</c> one character, and a backslash escapes <c>*</c>, <c>?</c> or a backslash.
/// </summary>
internal static class RepositoryGlob
{
    private const int AnyRun = -1, AnyOne = -2;

    public static int[] Compile(string pattern)
    {
        if (string.IsNullOrEmpty(pattern) || pattern.Length > 256 || pattern.Any(char.IsControl))
            throw Invalid("Repository globs require 1–256 characters without control characters.");
        var runes = pattern.EnumerateRunes().ToArray();
        var tokens = new List<int>(runes.Length);
        for (var index = 0; index < runes.Length; index++)
        {
            var value = runes[index];
            if (value.Value == '\\')
            {
                if (++index == runes.Length || runes[index].Value is not ('*' or '?' or '\\'))
                    throw Invalid("Backslash in a repository glob must escape *, ? or backslash.");
                tokens.Add(Rune.ToUpperInvariant(runes[index]).Value);
            }
            else if (value.Value == '*') { if (tokens.Count == 0 || tokens[^1] != AnyRun) tokens.Add(AnyRun); }
            else tokens.Add(value.Value == '?' ? AnyOne : Rune.ToUpperInvariant(value).Value);
        }
        return tokens.ToArray();
    }

    // Every retry spends the shared work bound; no regex engine is involved.
    public static bool Matches(string name, int[] pattern, ref long remaining)
    {
        Spend(ref remaining, name.Length);
        var text = name.EnumerateRunes().ToArray();
        var position = 0;
        var token = 0;
        var star = -1;
        var retry = 0;
        while (position < text.Length)
        {
            Spend(ref remaining, 1);
            if (token < pattern.Length && (pattern[token] == AnyOne || pattern[token] == Rune.ToUpperInvariant(text[position]).Value))
            {
                position++;
                token++;
            }
            else if (token < pattern.Length && pattern[token] == AnyRun)
            {
                star = token++;
                retry = position;
            }
            else if (star >= 0)
            {
                token = star + 1;
                position = ++retry;
            }
            else return false;
        }
        while (token < pattern.Length && pattern[token] == AnyRun)
        {
            Spend(ref remaining, 1);
            token++;
        }
        return token == pattern.Length;
    }

    public static void Spend(ref long remaining, int amount)
    {
        remaining -= amount;
        if (remaining < 0) throw new OperationFailure(FailureCode.ResourceExhausted, "Repository selection exceeded its bounded matching work; use narrower selectors.");
    }

    private static OperationFailure Invalid(string message) => new(FailureCode.InvalidArgument, message);
}
