using App = Corfedo.Contracts.Search;

namespace Corfedo.Channel.Api;

internal static partial class ApiMapping
{
    public static App.SearchCodeRequest ToApplication(SearchCode value) =>
        value is null || value.Query is null ? throw ApiNumbers.Invalid() : new()
        {
            Query = value.Query,
            Scope = value.Scope is { } scopeValue ? ToApplication(scopeValue) : null,
            Options = ToApplication(value.Options),
            Continuation = value.Continuation,
        };
    public static SearchCode ToPublic(App.SearchCodeRequest value) =>
        new()
        {
            Query = value.Query,
            Scope = value.Scope is { } scopeValue ? ToPublic(scopeValue) : null,
            Options = ToPublic(value.Options),
            Continuation = value.Continuation,
        };
    public static App.SearchCodeOptions ToApplication(SearchCodeOptions value) =>
        value is null ? throw ApiNumbers.Invalid() : new()
        {
            MaxRangesPerHit = value.MaxRangesPerHit,
            PageSize = value.PageSize,
            SnippetBytes = value.SnippetBytes,
            MaximumFileBytes = value.MaximumFileBytes,
            DeadlineMilliseconds = value.DeadlineMilliseconds,
            MaximumWorkUnits = value.MaximumWorkUnits is { } maximumWorkUnitsValue ? ApiNumbers.UInt64(maximumWorkUnitsValue) : null,
        };
    public static SearchCodeOptions ToPublic(App.SearchCodeOptions value) =>
        new()
        {
            MaxRangesPerHit = value.MaxRangesPerHit,
            PageSize = value.PageSize,
            SnippetBytes = value.SnippetBytes,
            MaximumFileBytes = value.MaximumFileBytes,
            DeadlineMilliseconds = value.DeadlineMilliseconds,
            MaximumWorkUnits = value.MaximumWorkUnits is { } maximumWorkUnitsValue ? ApiNumbers.Format(maximumWorkUnitsValue) : null,
        };
    public static App.CodeSearchOptions ToApplication(CodeSearchOptions value) =>
        value is null ? throw ApiNumbers.Invalid() : new()
        {
            ResultType = value.ResultType is { } type ? ToApplication(type) : null,
            MaxRangesPerHit = value.MaxRangesPerHit,
            PageSize = value.PageSize,
            SnippetBytes = value.SnippetBytes,
            MaximumFileBytes = value.MaximumFileBytes,
            DeadlineMilliseconds = value.DeadlineMilliseconds,
            MaximumWorkUnits = value.MaximumWorkUnits is { } maximumWorkUnitsValue ? ApiNumbers.UInt64(maximumWorkUnitsValue) : null,
        };
    public static CodeSearchOptions ToPublic(App.CodeSearchOptions value) =>
        new()
        {
            ResultType = value.ResultType is { } type ? ToPublic(type) : null,
            MaxRangesPerHit = value.MaxRangesPerHit,
            PageSize = value.PageSize,
            SnippetBytes = value.SnippetBytes,
            MaximumFileBytes = value.MaximumFileBytes,
            DeadlineMilliseconds = value.DeadlineMilliseconds,
            MaximumWorkUnits = value.MaximumWorkUnits is { } maximumWorkUnitsValue ? ApiNumbers.Format(maximumWorkUnitsValue) : null,
        };
    public static CodeSearchResult ToPublic(App.CodeSearchResult value) => value switch
    {
        App.CodeFileSearchResult file => new CodeFileSearchResult
        {
            Repository = file.Source.Repository,
            RepositoryId = ApiNumbers.Format(file.Source.RepositoryId),
            Path = file.Path,
            Revision = file.Source.Revision,
            ContentMatch = file.ContentMatch is not { } content ? null : new()
            {
                Ranges = content.Ranges.Select(ToPublic).ToArray(),
                RangesTruncated = content.RangesTruncated,
                Chunks = content.Chunks.Select(ToPublic).ToArray(),
                ChunksTruncated = content.ChunksTruncated
            }
        },
        App.CodeRepositorySearchResult repository => new CodeRepositorySearchResult
        {
            Repository = repository.Repository,
            RepositoryId = ApiNumbers.Format(repository.RepositoryId)
        },
        App.CodeSymbolSearchResult symbol => new CodeSymbolSearchResult
        {
            Repository = symbol.Source.Repository,
            RepositoryId = ApiNumbers.Format(symbol.Source.RepositoryId),
            Path = symbol.Path,
            Revision = symbol.Source.Revision,
            Status = ToPublic(symbol.Status),
            Snippet = symbol.Snippet,
            Symbol = symbol.Symbol is { } declaration ? ToPublic(declaration) : null
        },
        _ => throw ApiNumbers.Invalid()
    };
    public static CodeSearchCoverage ToPublic(App.CodeSearchCoverage value) =>
        new()
        {
            RepositoryId = ApiNumbers.Format(value.RepositoryId),
            Repository = value.Repository,
            State = ToPublic(value.State),
            Failure = ToPublic(value.Failure),
            PartialReasons = value.PartialReasons.Select(item => ToPublic(item)).ToArray(),
        };
    public static CodeSearchCoverageTotals ToPublic(App.CodeSearchCoverageTotals value) =>
        new()
        {
            Total = value.Total,
            Complete = value.Complete,
            Partial = value.Partial,
            Unavailable = value.Unavailable,
        };
    public static CodeSearchExecution ToPublic(App.CodeSearchExecution value) =>
        new()
        {
            WorkUnits = ApiNumbers.Format(value.WorkUnits),
            PartialReasons = value.PartialReasons.Select(item => ToPublic(item)).ToArray(),
        };
    public static CodeSearchPage ToPublic(App.CodeSearchPage value) =>
        new()
        {
            Status = ToPublic(value.Status),
            ResultType = ToPublic(value.ResultType),
            Results = value.Results.Select(ToPublic).ToArray(),
            Execution = value.Execution is { } executionValue ? ToPublic(executionValue) : null,
            Repositories = value.Repositories.Select(item => ToPublic(item)).ToArray(),
            Coverage = ToPublic(value.Coverage),
            Scope = value.Scope is { } scopeValue ? ToPublic(scopeValue) : null,
            ScopeReduced = value.ScopeReduced,
            OutputTruncated = value.OutputTruncated,
            Continuation = value.Continuation,
            RepositoryTable = value.RepositoryTable.Select(item => ToPublic(item)).ToArray(),
            UnsearchedTexts = value.UnsearchedTexts,
            DeclarationTotals = value.DeclarationTotals is { } totals ? ToPublic(totals) : null,
        };
    public static CodeDeclarationTotals ToPublic(App.CodeDeclarationTotals value) =>
        new()
        {
            Declarations = ApiNumbers.Format(value.Declarations),
            Repositories = value.Repositories.Select(item => new CodeDeclarationRepository
            {
                RepositoryId = ApiNumbers.Format(item.RepositoryId),
                Repository = item.Repository,
                Declarations = ApiNumbers.Format(item.Declarations),
            }).ToArray(),
            Languages = value.Languages.Select(item => new CodeDeclarationLanguage
            {
                Language = item.Language,
                Declarations = ApiNumbers.Format(item.Declarations),
            }).ToArray(),
            Complete = value.Complete,
        };
    public static CodeSearchRepository ToPublic(App.CodeSearchRepository value) =>
        new()
        {
            RepositoryId = ApiNumbers.Format(value.RepositoryId),
            Repository = value.Repository,
            Dependencies = value.Dependencies.Select(item => new CodeSearchRepositoryDependency
            {
                Value = item.Value,
                Package = item.Package,
                Installed = item.Installed,
                Declared = item.Declared,
            }).ToArray(),
        };
    public static App.LookupCodeSymbolsRequest ToApplication(LookupCodeSymbols value) =>
        value is null ? throw ApiNumbers.Invalid() : new()
        {
            Name = value.Name,
            Match = ToApplication(value.Match),
            CaseSensitive = value.CaseSensitive,
            Kind = value.Kind is { } kindValue ? ToApplication(kindValue) : null,
            Scope = value.Scope is { } scopeValue ? ToApplication(scopeValue) : null,
            Options = ToApplication(value.Options),
        };
    public static LookupCodeSymbols ToPublic(App.LookupCodeSymbolsRequest value) =>
        new()
        {
            Name = value.Name,
            Match = ToPublic(value.Match),
            CaseSensitive = value.CaseSensitive,
            Kind = value.Kind is { } kindValue ? ToPublicDeclaration(kindValue) : null,
            Scope = value.Scope is { } scopeValue ? ToPublic(scopeValue) : null,
            Options = ToPublic(value.Options),
        };
    public static CodeSymbolMatch ToPublic(App.CodeSymbolMatch value) =>
        new()
        {
            Repository = value.Source.Repository,
            RepositoryId = ApiNumbers.Format(value.Source.RepositoryId),
            Path = value.Path,
            Revision = value.Source.Revision,
            Status = ToPublic(value.Status),
            Snippet = value.Snippet,
            Symbol = value.Symbol is { } symbolValue ? ToPublic(symbolValue) : null,
        };
    public static CodeSymbolLookupPage ToPublic(App.LookupCodeSymbolsResponse value) =>
        new()
        {
            Status = ToPublic(value.Status),
            Matches = value.Matches.Select(item => ToPublic(item)).ToArray(),
            Execution = value.Execution is { } executionValue ? ToPublic(executionValue) : null,
            Scope = value.Scope is { } scopeValue ? ToPublic(scopeValue) : null,
            Coverage = ToPublic(value.Coverage),
            Repositories = value.Repositories.Select(item => ToPublic(item)).ToArray(),
            HasMore = value.HasMore,
            ScopeReduced = value.ScopeReduced,
            OutputTruncated = value.OutputTruncated,
        };
    public static App.CompleteCodeRequest ToApplication(CompleteCode value) =>
        value is null ? throw ApiNumbers.Invalid() : new()
        {
            Field = ToApplication(value.Field),
            Prefix = value.Prefix,
            CaseSensitive = value.CaseSensitive,
            Scope = value.Scope is { } scopeValue ? ToApplication(scopeValue) : null,
            Limit = value.Limit,
            DeadlineMilliseconds = value.DeadlineMilliseconds,
            MaximumWorkUnits = value.MaximumWorkUnits is { } maximumWorkUnitsValue ? ApiNumbers.UInt64(maximumWorkUnitsValue) : null,
        };
    public static CompleteCode ToPublic(App.CompleteCodeRequest value) =>
        new()
        {
            Field = ToPublic(value.Field),
            Prefix = value.Prefix,
            CaseSensitive = value.CaseSensitive,
            Scope = value.Scope is { } scopeValue ? ToPublic(scopeValue) : null,
            Limit = value.Limit,
            DeadlineMilliseconds = value.DeadlineMilliseconds,
            MaximumWorkUnits = value.MaximumWorkUnits is { } maximumWorkUnitsValue ? ApiNumbers.Format(maximumWorkUnitsValue) : null,
        };
    public static CodeCompletions ToPublic(App.CompleteCodeResponse value) =>
        new()
        {
            Status = ToPublic(value.Status),
            Suggestions = value.Suggestions,
            Execution = value.Execution is { } executionValue ? ToPublic(executionValue) : null,
            HasMore = value.HasMore,
            ScopeReduced = value.ScopeReduced,
            OutputTruncated = value.OutputTruncated,
        };
    private static App.CodeSearchStatus ToApplication(CodeSearchStatus value) => value switch
    {
        CodeSearchStatus.Complete => App.CodeSearchStatus.Complete,
        CodeSearchStatus.Partial => App.CodeSearchStatus.Partial,
        CodeSearchStatus.Unavailable => App.CodeSearchStatus.Unavailable,
        _ => throw ApiNumbers.Invalid(),
    };
    private static CodeSearchStatus ToPublic(App.CodeSearchStatus value) => value switch
    {
        App.CodeSearchStatus.Complete => CodeSearchStatus.Complete,
        App.CodeSearchStatus.Partial => CodeSearchStatus.Partial,
        App.CodeSearchStatus.Unavailable => CodeSearchStatus.Unavailable,
        _ => throw ApiNumbers.Invalid(),
    };
    private static App.SearchCoverageState ToApplication(SearchCoverageState value) => value switch
    {
        SearchCoverageState.Complete => App.SearchCoverageState.Complete,
        SearchCoverageState.Continuable => App.SearchCoverageState.Continuable,
        SearchCoverageState.Partial => App.SearchCoverageState.Partial,
        SearchCoverageState.Unavailable => App.SearchCoverageState.Unavailable,
        _ => throw ApiNumbers.Invalid(),
    };
    private static SearchCoverageState ToPublic(App.SearchCoverageState value) => value switch
    {
        App.SearchCoverageState.Complete => SearchCoverageState.Complete,
        App.SearchCoverageState.Continuable => SearchCoverageState.Continuable,
        App.SearchCoverageState.Partial => SearchCoverageState.Partial,
        App.SearchCoverageState.Unavailable => SearchCoverageState.Unavailable,
        _ => throw ApiNumbers.Invalid(),
    };
    private static App.SearchCoverageFailure ToApplication(SearchCoverageFailure value) => value switch
    {
        SearchCoverageFailure.None => App.SearchCoverageFailure.None,
        SearchCoverageFailure.Unavailable => App.SearchCoverageFailure.Unavailable,
        SearchCoverageFailure.Rejected => App.SearchCoverageFailure.Rejected,
        SearchCoverageFailure.ResourceLimit => App.SearchCoverageFailure.ResourceLimit,
        SearchCoverageFailure.Deadline => App.SearchCoverageFailure.Deadline,
        SearchCoverageFailure.Cancelled => App.SearchCoverageFailure.Cancelled,
        SearchCoverageFailure.Unauthorized => App.SearchCoverageFailure.Unauthorized,
        SearchCoverageFailure.EngineFailure => App.SearchCoverageFailure.EngineFailure,
        SearchCoverageFailure.InvalidContinuation => App.SearchCoverageFailure.InvalidContinuation,
        SearchCoverageFailure.StaleSnapshot => App.SearchCoverageFailure.StaleSnapshot,
        SearchCoverageFailure.ScopeChanged => App.SearchCoverageFailure.ScopeChanged,
        SearchCoverageFailure.NotIndexed => App.SearchCoverageFailure.NotIndexed,
        _ => throw ApiNumbers.Invalid(),
    };
    private static SearchCoverageFailure ToPublic(App.SearchCoverageFailure value) => value switch
    {
        App.SearchCoverageFailure.None => SearchCoverageFailure.None,
        App.SearchCoverageFailure.Unavailable => SearchCoverageFailure.Unavailable,
        App.SearchCoverageFailure.Rejected => SearchCoverageFailure.Rejected,
        App.SearchCoverageFailure.ResourceLimit => SearchCoverageFailure.ResourceLimit,
        App.SearchCoverageFailure.Deadline => SearchCoverageFailure.Deadline,
        App.SearchCoverageFailure.Cancelled => SearchCoverageFailure.Cancelled,
        App.SearchCoverageFailure.Unauthorized => SearchCoverageFailure.Unauthorized,
        App.SearchCoverageFailure.EngineFailure => SearchCoverageFailure.EngineFailure,
        App.SearchCoverageFailure.InvalidContinuation => SearchCoverageFailure.InvalidContinuation,
        App.SearchCoverageFailure.StaleSnapshot => SearchCoverageFailure.StaleSnapshot,
        App.SearchCoverageFailure.ScopeChanged => SearchCoverageFailure.ScopeChanged,
        App.SearchCoverageFailure.NotIndexed => SearchCoverageFailure.NotIndexed,
        _ => throw ApiNumbers.Invalid(),
    };
    private static App.SearchPartialReason ToApplication(SearchPartialReason value) => value switch
    {
        SearchPartialReason.Deadline => App.SearchPartialReason.Deadline,
        SearchPartialReason.WorkLimit => App.SearchPartialReason.WorkLimit,
        SearchPartialReason.UnavailableArtifact => App.SearchPartialReason.UnavailableArtifact,
        SearchPartialReason.Cancelled => App.SearchPartialReason.Cancelled,
        SearchPartialReason.FilePolicySkip => App.SearchPartialReason.FilePolicySkip,
        SearchPartialReason.OutputTruncated => App.SearchPartialReason.OutputTruncated,
        _ => throw ApiNumbers.Invalid(),
    };
    private static SearchPartialReason ToPublic(App.SearchPartialReason value) => value switch
    {
        App.SearchPartialReason.Deadline => SearchPartialReason.Deadline,
        App.SearchPartialReason.WorkLimit => SearchPartialReason.WorkLimit,
        App.SearchPartialReason.UnavailableArtifact => SearchPartialReason.UnavailableArtifact,
        App.SearchPartialReason.Cancelled => SearchPartialReason.Cancelled,
        App.SearchPartialReason.FilePolicySkip => SearchPartialReason.FilePolicySkip,
        App.SearchPartialReason.OutputTruncated => SearchPartialReason.OutputTruncated,
        _ => throw ApiNumbers.Invalid(),
    };
    private static App.SymbolNameMatch ToApplication(SymbolNameMatch value) => value switch
    {
        SymbolNameMatch.Exact => App.SymbolNameMatch.Exact,
        SymbolNameMatch.Contains => App.SymbolNameMatch.Contains,
        SymbolNameMatch.Regex => App.SymbolNameMatch.Regex,
        _ => throw ApiNumbers.Invalid(),
    };
    private static SymbolNameMatch ToPublic(App.SymbolNameMatch value) => value switch
    {
        App.SymbolNameMatch.Exact => SymbolNameMatch.Exact,
        App.SymbolNameMatch.Contains => SymbolNameMatch.Contains,
        App.SymbolNameMatch.Regex => SymbolNameMatch.Regex,
        _ => throw ApiNumbers.Invalid(),
    };
    private static App.CodeCompletionField ToApplication(CodeCompletionField value) => value switch
    {
        CodeCompletionField.Filename => App.CodeCompletionField.Filename,
        CodeCompletionField.Path => App.CodeCompletionField.Path,
        CodeCompletionField.Symbol => App.CodeCompletionField.Symbol,
        _ => throw ApiNumbers.Invalid(),
    };
    private static CodeCompletionField ToPublic(App.CodeCompletionField value) => value switch
    {
        App.CodeCompletionField.Filename => CodeCompletionField.Filename,
        App.CodeCompletionField.Path => CodeCompletionField.Path,
        App.CodeCompletionField.Symbol => CodeCompletionField.Symbol,
        _ => throw ApiNumbers.Invalid(),
    };
}
