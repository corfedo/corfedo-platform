namespace Corfedo.Channel.Api;

public sealed record CodeSearchPage
{
    public required CodeSearchStatus Status { get; init; }
    public CodeResultType ResultType { get; init; } = CodeResultType.File;
    public IReadOnlyList<CodeSearchResult> Results { get; init; } = [];
    public CodeSearchExecution? Execution { get; init; }
    public IReadOnlyList<CodeSearchCoverage> Repositories { get; init; } = [];
    public CodeSearchCoverageTotals Coverage { get; init; } = new();
    public ResolvedSearchScope? Scope { get; init; }
    public bool ScopeReduced { get; init; }
    public bool OutputTruncated { get; init; }
    public string? Continuation { get; init; }
    // Every repository the page names, with the package versions behind its depends_on: matches.
    public IReadOnlyList<CodeSearchRepository> RepositoryTable { get; init; } = [];
    // The texts of the query's bare words that have only short or common words and were not searched, in query order; empty when
    // every text was searched. Quoting such a text matches it exactly.
    public IReadOnlyList<string> UnsearchedTexts { get; init; } = [];
    // The declarations a symbol search matches in its whole scope, on every page of the search; absent on other pages.
    public CodeDeclarationTotals? DeclarationTotals { get; init; }
}
