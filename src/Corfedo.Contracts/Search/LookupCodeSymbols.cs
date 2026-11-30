using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Search;

public enum SymbolNameMatch { Exact, Contains, Regex }

[Operation("search.symbols.lookup", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api)]
[RequiresRepositories(RepositoryPermissions.CodeRead)]
[ReadAdmitted]
[MessagePackObject]
public sealed record LookupCodeSymbolsRequest : IOperation<LookupCodeSymbolsResponse>
{
    // Exact/contains names are bounded to 1024 UTF-8 bytes; Rust regex patterns to 256.
    [Key(0)] public required string Name { get; init; }
    [Key(1)] public SymbolNameMatch Match { get; init; }
    [Key(2)] public bool CaseSensitive { get; init; } = true;
    [Key(3)] public CodeSymbolKind? Kind { get; init; }
    [Key(4)] public SearchScope? Scope { get; init; }
    // Lookup supports page, snippet, file and execution bounds.
    [Key(5)] public CodeSearchOptions Options { get; init; } = new();
}

[MessagePackObject]
public sealed record CodeSymbolMatch
{
    [Key(0)] public required CodeSourceRevision Source { get; init; }
    // Set when the declaration was read.
    [Key(1)] public string? Path { get; init; }
    [Key(2)] public required CodeReadStatus Status { get; init; }
    [Key(3)] public string? Snippet { get; init; }
    [Key(4)] public CodeSymbol? Symbol { get; init; }
    // The engine's language label of the file; set with Path.
    [Key(5)] public string? Language { get; init; }
}

[MessagePackObject]
public sealed record LookupCodeSymbolsResponse
{
    [Key(0)] public required CodeSearchStatus Status { get; init; }
    [Key(1)] public IReadOnlyList<CodeSymbolMatch> Matches { get; init; } = [];
    [Key(2)] public CodeSearchExecution? Execution { get; init; }
    [Key(3)] public ResolvedSearchScope? Scope { get; init; }
    [Key(4)] public CodeSearchCoverageTotals Coverage { get; init; } = new();
    [Key(5)] public IReadOnlyList<CodeSearchCoverage> Repositories { get; init; } = [];
    // The lookup returns its first page, without a continuation. HasMore: more matching declarations follow the page; set only on a
    // complete page.
    [Key(6)] public bool HasMore { get; init; }
    [Key(7)] public bool ScopeReduced { get; init; }
    [Key(8)] public bool OutputTruncated { get; init; }
    // Every repository the page names, as in CodeSearchPage.RepositoryTable.
    [Key(9)] public IReadOnlyList<CodeSearchRepository> RepositoryTable { get; init; } = [];
}
