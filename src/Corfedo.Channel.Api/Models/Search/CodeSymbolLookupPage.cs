namespace Corfedo.Channel.Api;

public sealed record CodeSymbolLookupPage
{
    public required CodeSearchStatus Status { get; init; }
    public IReadOnlyList<CodeSymbolMatch> Matches { get; init; } = [];
    public CodeSearchExecution? Execution { get; init; }
    public ResolvedSearchScope? Scope { get; init; }
    public CodeSearchCoverageTotals Coverage { get; init; } = new();
    public IReadOnlyList<CodeSearchCoverage> Repositories { get; init; } = [];
    public bool HasMore { get; init; }
    public bool ScopeReduced { get; init; }
    public bool OutputTruncated { get; init; }
}
