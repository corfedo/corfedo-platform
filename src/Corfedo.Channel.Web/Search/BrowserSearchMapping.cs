using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;

namespace Corfedo.Channel.Web;

internal static class BrowserSearchMapping
{
    // Browser enums mirror the Gateway enums by member name.
    internal static T As<T>(Enum value) where T : struct, Enum =>
        Enum.Parse<T>(Enum.GetName(value.GetType(), value) ?? throw new InvalidOperationException($"Unknown {value.GetType().Name} value."));
    // Browser input: query-string binding accepts undefined numeric values.
    internal static T Input<T>(Enum value) where T : struct, Enum => Enum.GetName(value.GetType(), value) is { } name ? Enum.Parse<T>(name)
        : throw new OperationFailure(FailureCode.InvalidArgument, $"Unknown {value.GetType().Name} value.");

    internal static BrowserCodeSearchPage Page(CodeSearchPage page) => new()
    {
        Status = As<BrowserCodeSearchStatus>(page.Status), ResultType = As<BrowserCodeResultType>(page.ResultType),
        Results = page.Results.Select(Result).ToArray(),
        Execution = page.Execution is { } execution ? new() { WorkUnits = execution.WorkUnits, ArtifactsExamined = execution.ArtifactsExamined,
            PartialReasons = execution.PartialReasons.Select(x => As<BrowserSearchPartialReason>(x)).ToArray() } : null,
        Repositories = page.Repositories.Select(x => new BrowserRepositoryCoverage { RepositoryId = BrowserMapping.Revision(x.RepositoryId), Repository = x.Repository,
            State = As<BrowserSearchCoverageState>(x.State), Failure = As<BrowserSearchCoverageFailure>(x.Failure),
            PartialReasons = x.PartialReasons.Select(x => As<BrowserSearchPartialReason>(x)).ToArray() }).ToArray(),
        Coverage = new() { Total = page.Coverage.Total, Complete = page.Coverage.Complete, Partial = page.Coverage.Partial, Unavailable = page.Coverage.Unavailable },
        Scope = page.Scope is { } scope ? Scope(scope) : null,
        ScopeReduced = page.ScopeReduced, OutputTruncated = page.OutputTruncated, Continuation = page.Continuation,
        Diagnostics = page.Diagnostics is { } diagnostics ? Diagnostics(diagnostics) : null,
        RepositoryTable = Table(page.RepositoryTable), UnsearchedTexts = page.UnsearchedTexts,
        DeclarationTotals = page.DeclarationTotals is { } totals ? new()
        {
            Declarations = totals.Declarations, Complete = totals.Complete,
            Repositories = totals.Repositories.Select(x => new BrowserDeclarationRepository { RepositoryId = BrowserMapping.Revision(x.RepositoryId),
                Repository = x.Repository, Declarations = x.Declarations }).ToArray(),
            Languages = totals.Languages.Select(x => new BrowserDeclarationLanguage { Language = x.Language, Declarations = x.Declarations }).ToArray()
        } : null
    };

    internal static BrowserCodeTallyResult Tally(TallyCodeResponse tally) => new()
    {
        Files = tally.Files, Complete = tally.Complete,
        Repositories = tally.Repositories.Select(x => new BrowserTallyRepository { RepositoryId = BrowserMapping.Revision(x.RepositoryId),
            Repository = x.Repository, Files = x.Files }).ToArray(),
        Languages = tally.Languages.Select(x => new BrowserTallyLanguage { Language = x.Language, Files = x.Files }).ToArray(),
        NotSearched = tally.NotSearched.Select(x => new BrowserTallyGap { RepositoryId = BrowserMapping.Revision(x.RepositoryId),
            Repository = x.Repository, Failure = As<BrowserSearchCoverageFailure>(x.Failure) }).ToArray(),
        UnsearchedTexts = tally.UnsearchedTexts
    };

    internal static IReadOnlyList<BrowserSearchRepository> Table(IReadOnlyList<CodeSearchRepository> table) => table.Select(x => new BrowserSearchRepository
        { RepositoryId = BrowserMapping.Revision(x.RepositoryId), Repository = x.Repository, Host = x.Host, Provider = x.Provider, Owner = x.Owner, Name = x.Name,
            Archived = x.Archived, Fork = x.Fork, Public = x.Public,
            Dependencies = x.Dependencies.Select(d => new BrowserSearchRepositoryDependency { Value = d.Value, Package = d.Package, Installed = d.Installed,
                Declared = d.Declared }).ToArray() }).ToArray();

    private static BrowserResolvedSearchScope Scope(ResolvedSearchScope scope) => new()
    {
        IncludedCount = scope.IncludedCount, ExcludedCount = scope.ExcludedCount, Ignored = scope.Ignored.Select(Ignored).ToArray(),
        Exclusions = scope.Exclusions.Select(x => new BrowserScopeExclusion { Qualifier = x.Qualifier, Value = x.Value, Negated = x.Negated,
            Reason = As<BrowserScopeExclusionReason>(x.Reason), Repositories = x.Repositories,
            RepositoryIds = x.RepositoryIds.Select(BrowserMapping.Revision).ToArray() }).ToArray(),
        ExclusionTotals = scope.ExclusionTotals.Select(x => new BrowserScopeExclusionTotal { Qualifier = x.Qualifier,
            Reason = As<BrowserScopeExclusionReason>(x.Reason), Repositories = x.Repositories }).ToArray(),
        Contexts = scope.Contexts.Select(x => new BrowserScopeContext { ContextId = x.ContextId, Name = x.Name, Owner = As<BrowserContextOwner>(x.Owner) }).ToArray()
    };
    private static BrowserIgnoredScope Ignored(IgnoredScopeEntry entry) => entry switch
    {
        IgnoredRepositorySelection repository => new() { Kind = BrowserIgnoredScopeKind.Repository, Excluded = repository.Excluded, Value = repository.Selector switch
        {
            RepositoryIdSelector id => BrowserMapping.Revision(id.RepositoryId), RepositoryNameSelector name => name.Name,
            RepositoryGlobSelector glob => glob.Pattern, RepositoryRegexSelector regex => regex.Pattern,
            _ => throw new InvalidOperationException("Unknown repository selector.")
        } },
        IgnoredContextSelection context => new() { Kind = BrowserIgnoredScopeKind.Context, Excluded = context.Excluded, Value = context.Name, ContextId = context.ContextId },
        IgnoredOrganizationSelection organization => new() { Kind = BrowserIgnoredScopeKind.Organization, Excluded = organization.Excluded, Value = organization.Namespace },
        _ => throw new InvalidOperationException("Unknown ignored scope entry.")
    };

    private static BrowserCodeSearchResult Result(CodeSearchResult result) => result switch
    {
        CodeFileSearchResult file => new() { Kind = BrowserCodeSearchResultKind.File, RepositoryId = BrowserMapping.Revision(file.Source.RepositoryId),
            Repository = file.Source.Repository, Revision = file.Source.Revision, Path = file.Path, Language = file.Language,
            ContentMatch = file.ContentMatch is { } content ? new() { Ranges = content.Ranges.Select(Bytes).ToArray(), RangesTruncated = content.RangesTruncated,
                Chunks = content.Chunks.Select(Chunk).ToArray(), ChunksTruncated = content.ChunksTruncated } : null },
        CodeRepositorySearchResult repository => new() { Kind = BrowserCodeSearchResultKind.Repository,
            RepositoryId = BrowserMapping.Revision(repository.RepositoryId), Repository = repository.Repository },
        CodeSymbolSearchResult symbol => new() { Kind = BrowserCodeSearchResultKind.Symbol, RepositoryId = BrowserMapping.Revision(symbol.Source.RepositoryId),
            Repository = symbol.Source.Repository, Revision = symbol.Source.Revision, Path = symbol.Path, Language = symbol.Language, Status = As<BrowserCodeReadStatus>(symbol.Status),
            Snippet = symbol.Snippet, Symbol = symbol.Symbol is { } declaration ? Symbol(declaration) : null },
        _ => throw new InvalidOperationException("Unknown search result.")
    };
    private static BrowserCodeSymbol Symbol(CodeSymbol symbol) => new()
    { Id = symbol.Id, Name = symbol.Name, Kind = As<BrowserCodeSymbolKind>(symbol.Kind), Bytes = Bytes(symbol.Bytes), Lines = Lines(symbol.Lines), ParentId = symbol.ParentId };
    private static IReadOnlyList<BrowserSearchPartialReason> PartialReasons(CodeSearchExecution? execution) =>
        execution?.PartialReasons.Select(x => As<BrowserSearchPartialReason>(x)).ToArray() ?? [];
    private static BrowserSourceChunk Chunk(CodeSourceChunk chunk) => new()
    { Bytes = Bytes(chunk.Bytes), Lines = Lines(chunk.Lines), Content = chunk.Content, Highlights = chunk.Highlights.Select(Bytes).ToArray() };
    private static BrowserByteRange Bytes(CodeByteRange range) => new() { Start = range.Start, End = range.End };
    private static BrowserLineRange Lines(CodeLineRange range) => new() { Start = range.Start, End = range.End };

    internal static BrowserSearchDiagnostics Diagnostics(SearchDiagnostics diagnostics) => new()
    {
        Phases = new() { PrepareUs = diagnostics.Phases.PrepareUs, ExecuteUs = diagnostics.Phases.ExecuteUs,
            CompleteUs = diagnostics.Phases.CompleteUs, TotalUs = diagnostics.Phases.TotalUs },
        Groups = diagnostics.Groups.Select(group => new BrowserSearchGroupDiagnostics { Index = group.Index, Repositories = group.Repositories,
            Attempts = group.Attempts.Select(x => new BrowserSearchAttempt { NodeId = x.NodeId, Outcome = As<BrowserSearchAttemptOutcome>(x.Outcome),
                LeaseUs = x.LeaseUs, GatewayQueueUs = x.GatewayQueueUs, CallUs = x.CallUs, EngineQueueUs = x.EngineQueueUs,
                EngineComputeUs = x.EngineComputeUs }).ToArray() }).ToArray()
    };
    internal static BrowserSourceFile File(ReadCodeFileResponse response) => new()
    {
        Status = As<BrowserCodeReadStatus>(response.Status), Repository = response.Repository, Path = response.Path, Revision = response.Revision,
        CurrentRevision = response.CurrentRevision, Language = response.Language, Content = response.Content,
        Bytes = response.Bytes is { } bytes ? Bytes(bytes) : null, Lines = response.Lines is { } lines ? Lines(lines) : null, LineCount = response.LineCount,
        FileSizeBytes = response.FileSizeBytes, Truncated = response.Truncated, LastLinePartial = response.LastLinePartial,
        ContentOmitted = response.ContentOmitted
    };

    internal static BrowserCodeTree Tree(ListCodeTreeResponse response) => new()
    {
        Status = As<BrowserCodeReadStatus>(response.Status), Repository = response.Repository, Revision = response.Revision, CurrentRevision = response.CurrentRevision,
        Entries = response.Entries.Select(x => new BrowserCodeTreeEntry { Path = x.Path, Directory = x.Directory, SizeBytes = x.SizeBytes }).ToArray(),
        PartialReasons = PartialReasons(response.Execution), Continuation = response.Continuation
    };

    internal static BrowserFileSymbols Symbols(ListCodeSymbolsResponse response) => new()
    {
        Status = As<BrowserCodeReadStatus>(response.Status), Repository = response.Repository, Path = response.Path, Revision = response.Revision,
        CurrentRevision = response.CurrentRevision, Symbols = response.Symbols.Select(Symbol).ToArray(), PartialReasons = PartialReasons(response.Execution),
        Continuation = response.Continuation
    };

    internal static BrowserSymbolLookup Lookup(LookupCodeSymbolsResponse response) => new()
    {
        Status = As<BrowserCodeSearchStatus>(response.Status),
        Matches = response.Matches.Select(x => new BrowserCodeSearchResult { Kind = BrowserCodeSearchResultKind.Symbol,
            RepositoryId = BrowserMapping.Revision(x.Source.RepositoryId), Repository = x.Source.Repository, Revision = x.Source.Revision, Path = x.Path,
            Status = As<BrowserCodeReadStatus>(x.Status), Snippet = x.Snippet, Symbol = x.Symbol is { } symbol ? Symbol(symbol) : null }).ToArray(),
        PartialReasons = PartialReasons(response.Execution), HasMore = response.HasMore, OutputTruncated = response.OutputTruncated
    };

    internal static BrowserSearchHistory History(ListSearchHistoryResponse response) => new()
    {
        KeepSearchHistory = response.KeepSearchHistory,
        Entries = response.Entries.Select(x => new BrowserSearchHistoryEntry { EntryId = x.EntryId, Query = x.Query,
            CaseSensitive = x.CaseMode == CodeCaseMode.Yes, ResultType = As<BrowserCodeResultType>(x.ResultType), LastSubmittedAt = x.LastSubmittedAt }).ToArray()
    };
}
