using System.ComponentModel;
using Corfedo.Contracts.Search;

namespace Corfedo.Tools.Records;

/// <summary>search_code: the page's status, the hits in rank order and the continuation.</summary>
public sealed record SearchCodeResult
{
    public required CodeSearchStatus Status { get; init; }
    public required IReadOnlyList<string> Causes { get; init; }
    public required IReadOnlyList<SearchHit> Hits { get; init; }
    public string? Continuation { get; init; }
}

/// <summary>
/// find_usages: the page's status, on the first page the declarations of the name and how many repositories declare it, the files with
/// uses in repository order and which of their repositories declare a symbol of the name themselves.
/// </summary>
public sealed record FindUsagesResult
{
    public required CodeSearchStatus Status { get; init; }
    public required IReadOnlyList<string> Causes { get; init; }
    [Description("first page only; at least this many unless declaringRepositoriesExact")]
    public int? DeclaringRepositories { get; init; }
    public required bool DeclaringRepositoriesExact { get; init; }
    [Description("first page only: the most relevant declarations")]
    public required IReadOnlyList<SearchHit> Declarations { get; init; }
    public required IReadOnlyList<SearchHit> Hits { get; init; }
    [Description("repositories of hits that declare their own symbol of the name; others may too unless declaredInExact")]
    public required IReadOnlyList<string> DeclaredIn { get; init; }
    public required bool DeclaredInExact { get; init; }
    public string? Continuation { get; init; }
}

/// <summary>
/// A file, symbol or repository hit with its excerpts. A symbol hit names the file that declares it; a repository hit has no path.
/// </summary>
public sealed record SearchHit
{
    public required string Ref { get; init; }
    public required string Repository { get; init; }
    public string? Revision { get; init; }
    public string? Path { get; init; }
    public SearchSymbol? Symbol { get; init; }
    public required IReadOnlyList<SearchExcerpt> Excerpts { get; init; }
    [Description("matches beyond its excerpts")]
    public required bool MoreMatches { get; init; }
    [Description("with depends_on:")]
    public IReadOnlyList<SearchDependency>? Dependencies { get; init; }
}

public sealed record SearchSymbol
{
    public required string Kind { get; init; }
    public required string Name { get; init; }
}

/// <summary>Consecutive lines of a hit, one-based and inclusive, with the lines that hold a match.</summary>
public sealed record SearchExcerpt
{
    public required int StartLine { get; init; }
    public required int EndLine { get; init; }
    public required string Text { get; init; }
    public required IReadOnlyList<int> MatchedLines { get; init; }
}

/// <summary>A depends_on: value with the installed versions it matched, or its declared requirements without them.</summary>
public sealed record SearchDependency
{
    public required string Package { get; init; }
    public required IReadOnlyList<string> Installed { get; init; }
    public required IReadOnlyList<string> Declared { get; init; }
}
