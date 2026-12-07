using Corfedo.Contracts.Authorization;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Search;

// Search: text in the query grammar with whole-query scope qualifiers, parsed into one tree that the engine's Search runs.
[Operation("search.code", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api, PlatformRole.Mcp, PlatformRole.AiExecutor, PlatformRole.AiScripts)]
[RequiresRepositories(RepositoryPermissions.CodeRead)]
[ReadAdmitted]
[MessagePackObject]
public sealed record SearchCodeRequest : IOperation<SearchCodeResponse>
{
    [Key(0)] public required string Query { get; init; }
    [Key(1)] public SearchScope? Scope { get; init; }
    [Key(2)] public SearchCodeOptions Options { get; init; } = new();
    [Key(3)] public string? Continuation { get; init; }
    // Only explicit browser search-page submissions are eligible; history and provenance never identify a continuation.
    [Key(4)] public SearchHistoryRecording History { get; init; }
}

[MessagePackObject]
public sealed record SearchCodeResponse
{
    [Key(0)] public required CodeSearchPage Page { get; init; }
}
[MessagePackObject]
public sealed record SearchCodeOptions
{
    [Key(0)] public int? MaxRangesPerHit { get; init; }
    [Key(1)] public int? PageSize { get; init; }
    [Key(2)] public int? SnippetBytes { get; init; }
    [Key(3)] public int? MaximumFileBytes { get; init; }
    [Key(5)] public int? DeadlineMilliseconds { get; init; }
    [Key(6)] public ulong? MaximumWorkUnits { get; init; }
    // Returned only when the tenant's SearchDiagnostics setting allows the caller.
    [Key(7)] public bool IncludeDiagnostics { get; init; }
    // Preview bytes per declaration for type:symbol results; SnippetBytes when omitted.
    [Key(8)] public int? SymbolSnippetBytes { get; init; }
}
[MessagePackObject]
public sealed record CodeSearchOptions
{
    // Symbol lookups and usage searches take none; a search sets it from its text.
    [Key(0)] public CodeResultType? ResultType { get; init; }
    [Key(1)] public int? MaxRangesPerHit { get; init; }
    [Key(2)] public int? PageSize { get; init; }
    [Key(3)] public int? SnippetBytes { get; init; }
    [Key(4)] public int? MaximumFileBytes { get; init; }
    [Key(6)] public int? DeadlineMilliseconds { get; init; }
    [Key(7)] public ulong? MaximumWorkUnits { get; init; }
    // Returned only when the tenant's SearchDiagnostics setting allows the caller.
    [Key(8)] public bool IncludeDiagnostics { get; init; }
    // Preview bytes per declaration for type:symbol results; SnippetBytes when omitted.
    [Key(9)] public int? SymbolSnippetBytes { get; init; }
}
public enum CodeSearchStatus { Complete, Partial, Unavailable }
public enum SearchCoverageState { Complete, Continuable, Partial, Unavailable }
// NotIndexed: the repository has no serving build yet (never indexed, or indexing disabled).
public enum SearchCoverageFailure { None, Unavailable, Rejected, ResourceLimit, Deadline, Cancelled, Unauthorized, EngineFailure, InvalidContinuation, StaleSnapshot, ScopeChanged, NotIndexed }
public enum SearchPartialReason { Deadline = 1, WorkLimit, UnavailableArtifact, Cancelled, FilePolicySkip, OutputTruncated }
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(CodeFileSearchResult), "file")]
[JsonDerivedType(typeof(CodeRepositorySearchResult), "repository")]
[JsonDerivedType(typeof(CodeSymbolSearchResult), "symbol")]
[Union(0, typeof(CodeFileSearchResult))]
[Union(1, typeof(CodeRepositorySearchResult))]
[Union(2, typeof(CodeSymbolSearchResult))]
public abstract record CodeSearchResult;
[MessagePackObject]
public sealed record CodeFileSearchResult : CodeSearchResult
{
    [Key(0)] public required CodeSourceRevision Source { get; init; }
    [Key(1)] public required string Path { get; init; }
    // Null when no occurrence of the terms was found in the file, for a hit through its path or a declared name.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [Key(2)] public CodeContentMatch? ContentMatch { get; init; }
    // The engine's language label of the file.
    [Key(4)] public required string Language { get; init; }
}
[MessagePackObject]
public sealed record CodeContentMatch
{
    [Key(0)] public IReadOnlyList<CodeByteRange> Ranges { get; init; } = [];
    [Key(1)] public bool RangesTruncated { get; init; }
    [Key(2)] public IReadOnlyList<CodeSourceChunk> Chunks { get; init; } = [];
    [Key(3)] public bool ChunksTruncated { get; init; }
}
[MessagePackObject]
public sealed record CodeRepositorySearchResult : CodeSearchResult
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required string Repository { get; init; }
}
// A symbol declaration returned for type:symbol.
[MessagePackObject]
public sealed record CodeSymbolSearchResult : CodeSearchResult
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
public sealed record CodeSearchCoverage
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long RepositoryId { get; init; }
    // The canonical name.
    [Key(1)] public required string Repository { get; init; }
    [Key(2)] public required SearchCoverageState State { get; init; }
    [Key(3)] public SearchCoverageFailure Failure { get; init; }
    [Key(4)] public IReadOnlyList<SearchPartialReason> PartialReasons { get; init; } = [];
}
[MessagePackObject]
public sealed record CodeSearchCoverageTotals
{
    [Key(0)] public int Total { get; init; }
    // Complete coverage includes exhausted groups and groups with another page.
    [Key(1)] public int Complete { get; init; }
    [Key(2)] public int Partial { get; init; }
    [Key(3)] public int Unavailable { get; init; }
}
[MessagePackObject]
public sealed record CodeSearchExecution
{
    [Key(0)] public required ulong WorkUnits { get; init; }
    [Key(1)] public required ulong ArtifactsExamined { get; init; }
    [Key(2)] public required ulong RetainedResults { get; init; }
    [Key(3)] public IReadOnlyList<SearchPartialReason> PartialReasons { get; init; } = [];
}
/// <summary>Where a read spent its time: Gateway phases and every engine attempt per execution group. Times are microseconds.</summary>
[MessagePackObject]
public sealed record SearchDiagnostics
{
    [Key(0)] public required SearchPhaseTimes Phases { get; init; }
    [Key(1)] public IReadOnlyList<SearchGroupDiagnostics> Groups { get; init; } = [];
}
[MessagePackObject]
public sealed record SearchPhaseTimes
{
    // Admission, scope preparation and planning.
    [Key(0)] public required long PrepareUs { get; init; }
    // Engine calls for every group.
    [Key(1)] public required long ExecuteUs { get; init; }
    // Authority confirmation and result mapping.
    [Key(2)] public required long CompleteUs { get; init; }
    [Key(3)] public required long TotalUs { get; init; }
}
[MessagePackObject]
public sealed record SearchGroupDiagnostics
{
    [Key(0)] public required int Index { get; init; }
    [Key(1)] public required int Repositories { get; init; }
    // In order; a failed transport attempt is followed by its failover.
    [Key(2)] public IReadOnlyList<SearchAttemptDiagnostics> Attempts { get; init; } = [];
    // The group's calls in the module ranking rounds before its search, in order; null when the search ran no rounds.
    [Key(3)] public IReadOnlyList<SearchRoundDiagnostics>? Rounds { get; init; }
}
[MessagePackObject]
public sealed record SearchRoundDiagnostics
{
    [Key(0)] public required ModuleRankingRound Round { get; init; }
    // The pass of the rank round, from 1: a pass that lost a group runs again. Always 1 for the statistics round.
    [Key(1)] public required int Pass { get; init; }
    // In order; a failed transport attempt is followed by its failover. Empty for a group that got no work in the round.
    [Key(2)] public IReadOnlyList<SearchAttemptDiagnostics> Attempts { get; init; } = [];
}
public enum ModuleRankingRound { Statistics, Rank }
[MessagePackObject]
public sealed record SearchAttemptDiagnostics
{
    // Absent when no replica could be selected.
    [Key(0)] public string? NodeId { get; init; }
    [Key(1)] public required SearchAttemptOutcome Outcome { get; init; }
    // Connection lease from the pool. Channels connect lazily, so a new connection's handshake falls in CallUs.
    [Key(2)] public required long LeaseUs { get; init; }
    // Wait for the Gateway's per-node admission.
    [Key(3)] public required long GatewayQueueUs { get; init; }
    // Engine call wall time from dispatch to response.
    [Key(4)] public required long CallUs { get; init; }
    // Engine compute admission and execution; absent without an engine page.
    [Key(5)] public long? EngineQueueUs { get; init; }
    [Key(6)] public long? EngineComputeUs { get; init; }
}
public enum SearchAttemptOutcome { Ok, Unavailable, Rejected, ResourceLimit, Deadline, Cancelled, Unauthorized, EngineFailure, InvalidContinuation, StaleSnapshot, ScopeChanged }
[MessagePackObject]
public sealed record CodeSearchPage
{
    [Key(0)] public required CodeSearchStatus Status { get; init; }
    [Key(1)] public CodeResultType ResultType { get; init; } = CodeResultType.File;
    [Key(2)] public IReadOnlyList<CodeSearchResult> Results { get; init; } = [];
    [Key(4)] public CodeSearchExecution? Execution { get; init; }
    // Only partial and unavailable repositories need individual coverage entries.
    [Key(6)] public IReadOnlyList<CodeSearchCoverage> Repositories { get; init; } = [];
    [Key(7)] public CodeSearchCoverageTotals Coverage { get; init; } = new();
    // The scope as resolved for this page; every page resolves it again, so it can change between pages.
    [Key(8)] public ResolvedSearchScope? Scope { get; init; }
    [Key(10)] public bool ScopeReduced { get; init; }
    [Key(11)] public bool OutputTruncated { get; init; }
    [Key(12)] public string? Continuation { get; init; }
    // Set only when the request asked for diagnostics and the caller may see them, also when no group returned an engine summary.
    [Key(14)] public SearchDiagnostics? Diagnostics { get; init; }
    // Every repository the page names: in results, coverage and scope exclusions, and those an exact negated repository selector
    // removed.
    [Key(15)] public IReadOnlyList<CodeSearchRepository> RepositoryTable { get; init; } = [];
    // The texts of the query's bare words that have only short or common words and were not searched, in query order; the same on
    // every page of the query. Quoting such a text matches it exactly.
    [Key(16)] public IReadOnlyList<string> UnsearchedTexts { get; init; } = [];
    // The declarations a type:symbol search matches in its whole scope, on every page of the search; null on other pages.
    [Key(17)] public CodeDeclarationTotals? DeclarationTotals { get; init; }
}
// The declarations a type:symbol search matches in its whole scope, in total, per repository and per language. Incomplete totals are lower
// bounds: a repository was not searched, a group did not answer or stopped at the deadline or the work allowance, or the scope lost a
// repository during the lookup. A repository that lost access is in no count.
[MessagePackObject]
public sealed record CodeDeclarationTotals
{
    [Key(0)] public ulong Declarations { get; init; }
    // Repositories with a matching declaration, by descending count, then repository ID.
    [Key(1)] public IReadOnlyList<CodeDeclarationRepository> Repositories { get; init; } = [];
    // File language labels with a matching declaration, by descending count, then label.
    [Key(2)] public IReadOnlyList<CodeDeclarationLanguage> Languages { get; init; } = [];
    [Key(3)] public bool Complete { get; init; }
}
[MessagePackObject]
public sealed record CodeDeclarationRepository
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long RepositoryId { get; init; }
    // The canonical name.
    [Key(1)] public required string Repository { get; init; }
    [Key(2)] public required ulong Declarations { get; init; }
}
[MessagePackObject]
public sealed record CodeDeclarationLanguage
{
    // The engine's language label, as on symbol results.
    [Key(0)] public required string Language { get; init; }
    [Key(1)] public required ulong Declarations { get; init; }
}
[MessagePackObject]
public sealed record CodeSearchRepository
{
    [Key(0)] public required long RepositoryId { get; init; }
    // The canonical name: Host, "/", Owner, "/", Name; Owner and its slash are absent for a name without a namespace.
    [Key(1)] public required string Repository { get; init; }
    // The forge origin without scheme: host, port and path prefix.
    [Key(2)] public required string Host { get; init; }
    [Key(3)] public required string Provider { get; init; }
    // The namespace, which org: matches; empty without one.
    [Key(4)] public required string Owner { get; init; }
    [Key(5)] public required string Name { get; init; }
    [Key(6)] public bool Archived { get; init; }
    [Key(7)] public bool Fork { get; init; }
    [Key(8)] public bool Public { get; init; }
    // Per positive depends_on: value the repository matched, the package versions behind the match.
    [Key(9)] public IReadOnlyList<CodeSearchRepositoryDependency> Dependencies { get; init; } = [];
}
/// <summary>
/// The package versions behind a repository's depends_on: match: the installed versions that matched, newest first, or, without an
/// installed instance, the declared ranges.
/// </summary>
[MessagePackObject]
public sealed record CodeSearchRepositoryDependency
{
    // The qualifier value as written, as in ScopeExclusion.Value.
    [Key(0)] public required string Value { get; init; }
    // The package name as the dependency evidence records it.
    [Key(1)] public required string Package { get; init; }
    [Key(2)] public IReadOnlyList<string> Installed { get; init; } = [];
    [Key(3)] public IReadOnlyList<string> Declared { get; init; } = [];
}
