using Corfedo.Contracts.Search;

namespace Corfedo.Features.Search.Query;

// Qualifiers are Gateway scope input, never nodes in the engine content AST.
public sealed record ParsedCodeQuery
{
    // For type:repo the pattern terms over repository names; for type:symbol only the kind and path filters remain in Symbol.
    public required CodeQuery Query { get; init; }
    public IReadOnlyList<ScopeClause> Scope { get; init; } = [];
    public CodeCaseMode CaseMode { get; init; }
    public CodeResultType ResultType { get; init; } = CodeResultType.File;
    // select:repo: the repositories containing matching files.
    public bool SelectRepository { get; init; }
    public SymbolQuery? Symbol { get; init; }
    public CodeQueryOptions Options { get; init; } = new();
}
// count: and timeout: from the search text; null where the text has none.
public sealed record CodeQueryOptions
{
    // The largest page the text asks for; count:all is int.MaxValue.
    public int? Count { get; init; }
    public TimeSpan? Timeout { get; init; }

    // The requested page size lowered to count:, which without one is up to the largest page.
    public int? PageSize(int? requested) => Count is { } count ? Math.Min(count, requested ?? CodeReadLimits.MaximumPageSize) : requested;
    // The requested deadline lowered to timeout:, which without one sets it.
    public int? DeadlineMilliseconds(int? requested) =>
        Timeout is { } timeout ? Math.Min((int)timeout.TotalMilliseconds, requested ?? int.MaxValue) : requested;
    public CodeSearchOptions Apply(CodeSearchOptions options) =>
        options with { PageSize = PageSize(options.PageSize), DeadlineMilliseconds = DeadlineMilliseconds(options.DeadlineMilliseconds) };
}
// The symbol lookup input of a type:symbol query. With Words the name matches every word at an identifier-token start, in any
// order or, with Phrase, consecutively; Name then joins the words.
public sealed record SymbolQuery
{
    public required string Name { get; init; }
    public required SymbolNameMatch Match { get; init; }
    public required bool CaseSensitive { get; init; }
    public CodeSymbolKind? Kind { get; init; }
    public string? PathRegex { get; init; }
    public string? Language { get; init; }
    public IReadOnlyList<string>? Words { get; init; }
    public bool Phrase { get; init; }
}
/// <summary>
/// One scope qualifier, or a union of positive ones written as an or group such as (repo:a or org:b). Every clause narrows the
/// repository set: a repository matches a clause when it matches any of its alternatives; a negated qualifier is a clause of its own
/// and removes its repositories.
/// </summary>
public sealed record ScopeClause
{
    public required IReadOnlyList<CodeScopeQualifier> Alternatives { get; init; }

    public static implicit operator ScopeClause(CodeScopeQualifier qualifier) => new() { Alternatives = [qualifier] };
    public bool Equals(ScopeClause? other) => other is not null && Alternatives.SequenceEqual(other.Alternatives);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var alternative in Alternatives) hash.Add(alternative);
        return hash.ToHashCode();
    }
    // The distinct qualifiers of the clauses, which resolve one at a time.
    public static IReadOnlyList<CodeScopeQualifier> Leaves(IReadOnlyList<ScopeClause> clauses) => [.. clauses.SelectMany(x => x.Alternatives).Distinct()];
}
// Every positive qualifier narrows the repository set; an excluded one removes its repositories.
public abstract record CodeScopeQualifier { public bool Excluded { get; init; } }
public sealed record RepositoryScopeQualifier : CodeScopeQualifier
{
    public required RepositoryRegexSelector Selector { get; init; }
    // The parser's validated matcher, so a request builds the pattern once; equality and hashing use the selector only.
    internal RepositoryNameMatcher? Matcher { get; init; }
    public bool Equals(RepositoryScopeQualifier? other) =>
        ReferenceEquals(this, other) || other is not null && base.Equals(other) && Selector == other.Selector;
    public override int GetHashCode() => HashCode.Combine(base.GetHashCode(), Selector);
}
// Repositories whose namespace (the name without its last segment) equals the value, case-insensitively.
public sealed record OrganizationScopeQualifier : CodeScopeQualifier { public required string Namespace { get; init; } }
public sealed record ContextScopeQualifier : CodeScopeQualifier { public required string Name { get; init; } }
public sealed record DependencyScopeQualifier : CodeScopeQualifier
{
    public required string Ecosystem { get; init; }
    public required string Package { get; init; }
    public string? VersionConstraint { get; init; }
}
public sealed record AdvisoryScopeQualifier : CodeScopeQualifier { public required string Identifier { get; init; } }
public enum RepositoryMetadataField { Archived, Fork, Visibility }
// archived: and fork: take yes (all), no or only; visibility: takes any, public or private.
public sealed record RepositoryMetadataScopeQualifier : CodeScopeQualifier
{
    public required RepositoryMetadataField Field { get; init; }
    public required string Value { get; init; }
}
