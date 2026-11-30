using System.Text.RegularExpressions;

namespace Corfedo.Channel.Mcp.Tests.Fixtures;

/// <summary>Reads the parts of tool text results the tests check.</summary>
internal static partial class McpText
{
    public static string? Continuation(string text) =>
        Lines(text).FirstOrDefault(x => x.StartsWith("continuation: ", StringComparison.Ordinal))?["continuation: ".Length..];

    /// <summary>The repository and short revision of each group header.</summary>
    public static (string Repository, string? Revision)[] Headers(string text) => [.. Lines(text).Where(x => x.StartsWith("## ", StringComparison.Ordinal))
        .Select(x => x[3..].Split(" revision ") is var parts && parts.Length > 1 ? (parts[0], (string?)parts[1].Split(' ')[0]) : (x[3..].Split(' ')[0], null))];

    /// <summary>The paths of a search's hits, in rank order within their groups.</summary>
    public static string[] Paths(string text) => [.. Lines(text).Where(Title).Select(x => x.Split(" (")[0])];

    /// <summary>The names of a listing: repositories, or a tree's entries.</summary>
    public static string[] Names(string text) => [.. Lines(text).Where(x => !x.StartsWith("## ", StringComparison.Ordinal) && !x.Contains(" (", StringComparison.Ordinal)
        && !x.StartsWith("continuation: ", StringComparison.Ordinal) && !x.StartsWith("status: ", StringComparison.Ordinal) && !RepositoryCount().IsMatch(x))
        .Select(x => x.Split(' ', '\t')[0])];

    /// <summary>The source lines of a result without their numbers.</summary>
    public static string Source(string text) => string.Concat(Lines(text).Where(Numbered).Select(x => x[(x.IndexOf('\t') + 1)..] + "\n"));

    private static bool Numbered(string line) => line.Length > 0 && char.IsAsciiDigit(line[0]) && line.Contains('\t', StringComparison.Ordinal);

    private static bool Title(string line) => line.Length > 0 && !Numbered(line) && !line.StartsWith('…')
        && !new[] { "## ", "status: ", "continuation: ", "no results" }.Any(x => line.StartsWith(x, StringComparison.Ordinal));

    // The first line of a repository listing: the number of repositories and this page's positions.
    [GeneratedRegex("^(no|[0-9]+) repositor(y|ies)(,|$)")]
    private static partial Regex RepositoryCount();

    private static IEnumerable<string> Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
}
