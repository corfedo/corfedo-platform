using System.Text.Json.Serialization;

namespace Corfedo.Channel.Web;

// Browser views of the Gateway search contracts. Repository IDs are decimal strings; byte ranges are half-open UTF-8 offsets as the
// Gateway returns them.

[JsonConverter(typeof(JsonStringEnumConverter<BrowserCodeSearchStatus>))]
public enum BrowserCodeSearchStatus { Complete, Partial, Unavailable }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserCodeResultType>))]
public enum BrowserCodeResultType { File, Path, Repository, Symbol }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserCodeSearchResultKind>))]
public enum BrowserCodeSearchResultKind { File, Repository, Symbol }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserSearchCoverageState>))]
public enum BrowserSearchCoverageState { Complete, Continuable, Partial, Unavailable }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserSearchCoverageFailure>))]
public enum BrowserSearchCoverageFailure { None, Unavailable, Rejected, ResourceLimit, Deadline, Cancelled, Unauthorized, EngineFailure, InvalidContinuation, StaleSnapshot, ScopeChanged, NotIndexed }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserSearchPartialReason>))]
public enum BrowserSearchPartialReason { Deadline, WorkLimit, UnavailableArtifact, Cancelled, FilePolicySkip, OutputTruncated }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserCodeReadStatus>))]
public enum BrowserCodeReadStatus { Found, NotFound, Stale, Unavailable }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserCodeSymbolKind>))]
public enum BrowserCodeSymbolKind { Function, Method, Class, Interface, Struct, Enum, Variable, Constant, Type, Module, Trait, Macro, Resource, Constructor, Property, Impl }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserIgnoredScopeKind>))]
public enum BrowserIgnoredScopeKind { Repository, Context, Organization }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserCodeCompletionField>))]
public enum BrowserCodeCompletionField { Filename, Path, Symbol }

/// <summary>Search. Scope, filters, case and result type are part of the query text.</summary>
public sealed record BrowserCodeSearch
{
    public required string Query { get; init; }
    public string? Continuation { get; init; }
    /// <summary>Set for search-page submissions; the Gateway records a successful first page in the actor's history.</summary>
    public bool RecordHistory { get; init; }
    /// <summary>Returns per-phase and per-node timings when the tenant's search diagnostics setting allows the caller.</summary>
    public bool IncludeDiagnostics { get; init; }
}

public sealed record BrowserCodeSearchPage
{
    public required BrowserCodeSearchStatus Status { get; init; }
    public required BrowserCodeResultType ResultType { get; init; }
    public required IReadOnlyList<BrowserCodeSearchResult> Results { get; init; }
    public BrowserSearchExecution? Execution { get; init; }
    /// <summary>Partial and unavailable repositories only.</summary>
    public required IReadOnlyList<BrowserRepositoryCoverage> Repositories { get; init; }
    public required BrowserSearchCoverageTotals Coverage { get; init; }
    /// <summary>The scope as resolved for this page; every page resolves it again.</summary>
    public BrowserResolvedSearchScope? Scope { get; init; }
    public required bool ScopeReduced { get; init; }
    public required bool OutputTruncated { get; init; }
    public string? Continuation { get; init; }
    /// <summary>Present when diagnostics were requested and allowed, also when no group returned an engine summary.</summary>
    public BrowserSearchDiagnostics? Diagnostics { get; init; }
    /// <summary>
    /// Every repository the page names: in results, coverage and scope exclusions, and those an exact negated repository selector
    /// removed.
    /// </summary>
    public required IReadOnlyList<BrowserSearchRepository> RepositoryTable { get; init; }
    /// <summary>
    /// The texts of the query's bare words that have only short or common words and were not searched, in query order; empty when every
    /// text was searched. Quoting such a text matches it exactly.
    /// </summary>
    public required IReadOnlyList<string> UnsearchedTexts { get; init; }
    /// <summary>The declarations a symbol search matches in its whole scope, on every page of the search; absent on other pages.</summary>
    public BrowserDeclarationTotals? DeclarationTotals { get; init; }
}
/// <summary>
/// The declarations a symbol search matches in its whole scope, in total, per repository and per language. Incomplete totals are lower
/// bounds.
/// </summary>
public sealed record BrowserDeclarationTotals
{
    public required ulong Declarations { get; init; }
    /// <summary>Repositories with a matching declaration, by descending count.</summary>
    public required IReadOnlyList<BrowserDeclarationRepository> Repositories { get; init; }
    /// <summary>File languages with a matching declaration, by descending count.</summary>
    public required IReadOnlyList<BrowserDeclarationLanguage> Languages { get; init; }
    public required bool Complete { get; init; }
}
public sealed record BrowserDeclarationRepository
{
    public required string RepositoryId { get; init; }
    /// <summary>The canonical name.</summary>
    public required string Repository { get; init; }
    public required ulong Declarations { get; init; }
}
public sealed record BrowserDeclarationLanguage
{
    public required string Language { get; init; }
    public required ulong Declarations { get; init; }
}
public sealed record BrowserSearchRepository
{
    public required string RepositoryId { get; init; }
    /// <summary>The canonical name: host, "/", owner, "/", name; the owner and its slash are absent for a name without a namespace.</summary>
    public required string Repository { get; init; }
    /// <summary>The forge origin without scheme: host, port and path prefix.</summary>
    public required string Host { get; init; }
    /// <summary>The forge provider, such as GitHub or GitLab.</summary>
    public required string Provider { get; init; }
    /// <summary>The namespace, which <c>org:</c> matches; empty without one.</summary>
    public required string Owner { get; init; }
    public required string Name { get; init; }
    public required bool Archived { get; init; }
    public required bool Fork { get; init; }
    public required bool Public { get; init; }
    /// <summary>Per positive <c>depends_on:</c> value the repository matched, the package versions behind the match.</summary>
    public required IReadOnlyList<BrowserSearchRepositoryDependency> Dependencies { get; init; }
}
/// <summary>The installed versions that matched, newest first, or, without an installed instance, the declared ranges.</summary>
public sealed record BrowserSearchRepositoryDependency
{
    /// <summary>The qualifier value as written, as in the scope exclusions.</summary>
    public required string Value { get; init; }
    /// <summary>The package name as the dependency evidence records it.</summary>
    public required string Package { get; init; }
    public required IReadOnlyList<string> Installed { get; init; }
    public required IReadOnlyList<string> Declared { get; init; }
}
/// <summary>A tally of a search: the query text as the search takes it.</summary>
public sealed record BrowserCodeTally
{
    public required string Query { get; init; }
}

/// <summary>
/// The files a search's text matches, in total, per repository and per language. An incomplete tally's counts are lower bounds. Symbol
/// and repository-name searches have no tally.
/// </summary>
public sealed record BrowserCodeTallyResult
{
    public required ulong Files { get; init; }
    /// <summary>Repositories with a matching file, by descending count.</summary>
    public required IReadOnlyList<BrowserTallyRepository> Repositories { get; init; }
    /// <summary>File languages with a matching file, by descending count.</summary>
    public required IReadOnlyList<BrowserTallyLanguage> Languages { get; init; }
    public required bool Complete { get; init; }
    /// <summary>Repositories in scope the tally did not search, with the cause.</summary>
    public required IReadOnlyList<BrowserTallyGap> NotSearched { get; init; }
    /// <summary>The query's texts that were not searched, as on the search's pages.</summary>
    public required IReadOnlyList<string> UnsearchedTexts { get; init; }
}
public sealed record BrowserTallyRepository
{
    public required string RepositoryId { get; init; }
    /// <summary>The canonical name.</summary>
    public required string Repository { get; init; }
    public required ulong Files { get; init; }
}
public sealed record BrowserTallyLanguage
{
    public required string Language { get; init; }
    public required ulong Files { get; init; }
}
public sealed record BrowserTallyGap
{
    public required string RepositoryId { get; init; }
    /// <summary>The canonical name.</summary>
    public required string Repository { get; init; }
    public required BrowserSearchCoverageFailure Failure { get; init; }
}
public sealed record BrowserSearchExecution
{
    public required ulong WorkUnits { get; init; }
    public required ulong ArtifactsExamined { get; init; }
    public required IReadOnlyList<BrowserSearchPartialReason> PartialReasons { get; init; }
}
/// <summary>Where a search spent its time. Times are microseconds.</summary>
public sealed record BrowserSearchDiagnostics
{
    public required BrowserSearchPhases Phases { get; init; }
    public required IReadOnlyList<BrowserSearchGroupDiagnostics> Groups { get; init; }
}
public sealed record BrowserSearchPhases
{
    public required long PrepareUs { get; init; }
    public required long ExecuteUs { get; init; }
    public required long CompleteUs { get; init; }
    public required long TotalUs { get; init; }
}
public sealed record BrowserSearchGroupDiagnostics
{
    public required int Index { get; init; }
    public required int Repositories { get; init; }
    /// <summary>In order; a failed attempt is followed by its failover.</summary>
    public required IReadOnlyList<BrowserSearchAttempt> Attempts { get; init; }
}
public sealed record BrowserSearchAttempt
{
    /// <summary>Absent when no replica could be selected.</summary>
    public string? NodeId { get; init; }
    public required BrowserSearchAttemptOutcome Outcome { get; init; }
    public required long LeaseUs { get; init; }
    public required long GatewayQueueUs { get; init; }
    public required long CallUs { get; init; }
    /// <summary>Absent when the engine returned no page.</summary>
    public long? EngineQueueUs { get; init; }
    public long? EngineComputeUs { get; init; }
}
[JsonConverter(typeof(JsonStringEnumConverter<BrowserSearchAttemptOutcome>))]
public enum BrowserSearchAttemptOutcome { Ok, Unavailable, Rejected, ResourceLimit, Deadline, Cancelled, Unauthorized, EngineFailure, InvalidContinuation, StaleSnapshot, ScopeChanged }
public sealed record BrowserRepositoryCoverage
{
    public required string RepositoryId { get; init; }
    /// <summary>The canonical name.</summary>
    public required string Repository { get; init; }
    public required BrowserSearchCoverageState State { get; init; }
    public required BrowserSearchCoverageFailure Failure { get; init; }
    public required IReadOnlyList<BrowserSearchPartialReason> PartialReasons { get; init; }
}
public sealed record BrowserSearchCoverageTotals
{
    public required int Total { get; init; }
    public required int Complete { get; init; }
    public required int Partial { get; init; }
    public required int Unavailable { get; init; }
}
/// <summary>
/// How many repositories the scope selects and excludes, the selections it ignored and the repositories depends_on: and affected_by:
/// could not decide.
/// </summary>
public sealed record BrowserResolvedSearchScope
{
    public required int IncludedCount { get; init; }
    public required int ExcludedCount { get; init; }
    public required IReadOnlyList<BrowserIgnoredScope> Ignored { get; init; }
    public required IReadOnlyList<BrowserScopeExclusion> Exclusions { get; init; }
    /// <summary>
    /// The repositories each kind of qualifier left out, by reason, each counted once per kind and reason however many of its qualifiers
    /// left it out.
    /// </summary>
    public required IReadOnlyList<BrowserScopeExclusionTotal> ExclusionTotals { get; init; }
    /// <summary>The saved contexts the scope used.</summary>
    public required IReadOnlyList<BrowserScopeContext> Contexts { get; init; }
}
public sealed record BrowserScopeExclusionTotal
{
    /// <summary>depends_on or affected_by.</summary>
    public required string Qualifier { get; init; }
    public required BrowserScopeExclusionReason Reason { get; init; }
    public required int Repositories { get; init; }
}
public sealed record BrowserScopeContext
{
    public required Guid ContextId { get; init; }
    public required string Name { get; init; }
    public required BrowserContextOwner Owner { get; init; }
}
[JsonConverter(typeof(JsonStringEnumConverter<BrowserScopeExclusionReason>))]
public enum BrowserScopeExclusionReason { NotAnalysed, Uncertain, NoAccess }
/// <summary>Repositories a depends_on: or affected_by: qualifier left out because its evidence could not decide them.</summary>
public sealed record BrowserScopeExclusion
{
    /// <summary>depends_on or affected_by.</summary>
    public required string Qualifier { get; init; }
    /// <summary>The qualifier value: ecosystem/package with an optional @constraint, or the advisory ID.</summary>
    public required string Value { get; init; }
    public required bool Negated { get; init; }
    public required BrowserScopeExclusionReason Reason { get; init; }
    public required int Repositories { get; init; }
    /// <summary>The first 20 of them; the page's repository table names them.</summary>
    public required IReadOnlyList<string> RepositoryIds { get; init; }
}
/// <summary>
/// A selection that matched nothing the actor can read: a repository selector, a saved context (unknown or inaccessible) or an org: owner.
/// </summary>
public sealed record BrowserIgnoredScope
{
    public required BrowserIgnoredScopeKind Kind { get; init; }
    /// <summary>The repository selector (ID, name or pattern), the context name or the owner as given; null for a context given only by ID.</summary>
    public string? Value { get; init; }
    public Guid? ContextId { get; init; }
    public required bool Excluded { get; init; }
}

/// <summary>One result: <c>Path</c>, <c>Revision</c> and <c>ContentMatch</c> for files; <c>Status</c>, <c>Snippet</c> and <c>Symbol</c> for symbols.</summary>
public sealed record BrowserCodeSearchResult
{
    public required BrowserCodeSearchResultKind Kind { get; init; }
    public required string RepositoryId { get; init; }
    /// <summary>The canonical name.</summary>
    public required string Repository { get; init; }
    /// <summary>The full commit SHA the hit was read at.</summary>
    public string? Revision { get; init; }
    public string? Path { get; init; }
    /// <summary>Absent when no occurrence of the terms was found in the file, for a hit through its path or a declared name.</summary>
    public BrowserContentMatch? ContentMatch { get; init; }
    /// <summary>The engine's language label of the file, for files and read symbols.</summary>
    public string? Language { get; init; }
    public BrowserCodeReadStatus? Status { get; init; }
    public string? Snippet { get; init; }
    public BrowserCodeSymbol? Symbol { get; init; }
}
public sealed record BrowserContentMatch
{
    /// <summary>Match ranges over the whole file.</summary>
    public required IReadOnlyList<BrowserByteRange> Ranges { get; init; }
    public required bool RangesTruncated { get; init; }
    public required IReadOnlyList<BrowserSourceChunk> Chunks { get; init; }
    public required bool ChunksTruncated { get; init; }
}
public sealed record BrowserSourceChunk
{
    /// <summary>The chunk's range in the file.</summary>
    public required BrowserByteRange Bytes { get; init; }
    public required BrowserLineRange Lines { get; init; }
    public required string Content { get; init; }
    /// <summary>Match ranges relative to <see cref="Content"/>.</summary>
    public required IReadOnlyList<BrowserByteRange> Highlights { get; init; }
}
public sealed record BrowserByteRange
{
    public required ulong Start { get; init; }
    public required ulong End { get; init; }
}
/// <summary>One-based inclusive lines; an empty range has End = Start - 1.</summary>
public sealed record BrowserLineRange
{
    public required uint Start { get; init; }
    public required uint End { get; init; }
}
public sealed record BrowserCodeSymbol
{
    public required uint Id { get; init; }
    public required string Name { get; init; }
    public required BrowserCodeSymbolKind Kind { get; init; }
    public required BrowserByteRange Bytes { get; init; }
    public required BrowserLineRange Lines { get; init; }
    public uint? ParentId { get; init; }
}

public sealed record BrowserSourceFile
{
    public required BrowserCodeReadStatus Status { get; init; }
    public required string Repository { get; init; }
    public required string Path { get; init; }
    public string? Revision { get; init; }
    /// <summary>The serving commit when the status is Stale.</summary>
    public string? CurrentRevision { get; init; }
    public string? Language { get; init; }
    /// <summary>The file bytes of the returned range, base64-encoded.</summary>
    public required byte[] Content { get; init; }
    public BrowserByteRange? Bytes { get; init; }
    public BrowserLineRange? Lines { get; init; }
    public required uint LineCount { get; init; }
    public required ulong FileSizeBytes { get; init; }
    public required bool Truncated { get; init; }
    /// <summary>The returned range ends inside a line, before the file end.</summary>
    public required bool LastLinePartial { get; init; }
    /// <summary>The file is above the build's file limit and its content is not stored; FileSizeBytes is its size.</summary>
    public required bool ContentOmitted { get; init; }
}

/// <summary>One page of a directory's entries at a build. Partial reasons without a continuation leave the listing incomplete.</summary>
public sealed record BrowserCodeTree
{
    public required BrowserCodeReadStatus Status { get; init; }
    public required string Repository { get; init; }
    public string? Revision { get; init; }
    /// <summary>The serving commit when the status is Stale.</summary>
    public string? CurrentRevision { get; init; }
    public required IReadOnlyList<BrowserCodeTreeEntry> Entries { get; init; }
    public required IReadOnlyList<BrowserSearchPartialReason> PartialReasons { get; init; }
    public string? Continuation { get; init; }
}
/// <summary>A file or directory by its repository-relative path; directories have no size.</summary>
public sealed record BrowserCodeTreeEntry
{
    public required string Path { get; init; }
    public required bool Directory { get; init; }
    public required ulong SizeBytes { get; init; }
}

/// <summary>One page of a file's symbols. Symbol and parent IDs are valid only within the response's revision.</summary>
public sealed record BrowserFileSymbols
{
    public required BrowserCodeReadStatus Status { get; init; }
    public required string Repository { get; init; }
    public required string Path { get; init; }
    public string? Revision { get; init; }
    /// <summary>The serving commit when the status is Stale.</summary>
    public string? CurrentRevision { get; init; }
    public required IReadOnlyList<BrowserCodeSymbol> Symbols { get; init; }
    public required IReadOnlyList<BrowserSearchPartialReason> PartialReasons { get; init; }
    public string? Continuation { get; init; }
}

/// <summary>Declarations named exactly as requested in one repository's published build: a bounded first page.</summary>
public sealed record BrowserSymbolLookup
{
    public required BrowserCodeSearchStatus Status { get; init; }
    public required IReadOnlyList<BrowserCodeSearchResult> Matches { get; init; }
    public required IReadOnlyList<BrowserSearchPartialReason> PartialReasons { get; init; }
    public required bool HasMore { get; init; }
    public required bool OutputTruncated { get; init; }
}

public sealed record BrowserCodeCompletions
{
    public required BrowserCodeSearchStatus Status { get; init; }
    public required IReadOnlyList<string> Suggestions { get; init; }
    /// <summary>Full paths of the matching files for the Filename and Path fields; empty for Symbol.</summary>
    public required IReadOnlyList<string> Paths { get; init; }
    public required bool HasMore { get; init; }
}

public sealed record BrowserSearchHistory
{
    public required bool KeepSearchHistory { get; init; }
    public required IReadOnlyList<BrowserSearchHistoryEntry> Entries { get; init; }
}
/// <summary>A submitted search, which replays through search.</summary>
public sealed record BrowserSearchHistoryEntry
{
    public required Guid EntryId { get; init; }
    public required string Query { get; init; }
    public required bool CaseSensitive { get; init; }
    public required BrowserCodeResultType ResultType { get; init; }
    public required DateTimeOffset LastSubmittedAt { get; init; }
}
public sealed record BrowserSearchHistoryRemoved
{
    public required int Removed { get; init; }
}
