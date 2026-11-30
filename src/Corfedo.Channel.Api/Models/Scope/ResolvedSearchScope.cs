namespace Corfedo.Channel.Api;

public sealed record ResolvedSearchScope
{
    public int IncludedCount { get; init; }
    public int ExcludedCount { get; init; }
    public IReadOnlyList<IgnoredScopeEntry> Ignored { get; init; } = [];
    public IReadOnlyList<ScopeExclusion> Exclusions { get; init; } = [];
    public IReadOnlyList<ResolvedScopeContext> Contexts { get; init; } = [];
    public IReadOnlyList<ScopeExclusionTotal> ExclusionTotals { get; init; } = [];
}
