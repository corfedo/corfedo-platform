using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Scope;
using Corfedo.Features.Search.Symbols;
using Corfedo.Runtime.Security;

namespace Corfedo.Features.Search.Execution;

/// <summary>
/// The search: the text is parsed into one tree with its scope qualifiers, the scope is resolved and pinned, the engine's Search runs
/// over the groups, their pages merge and the page continues from where it ends. type:symbol runs symbol lookup and type:repo the
/// repository-name search.
/// </summary>
public sealed class SearchCodeHandler(SearchFlow flow, SymbolLookup symbols) : IOperationHandler<SearchCodeRequest, SearchCodeResponse>
{
    public async ValueTask<SearchCodeResponse> Handle(SearchCodeRequest request, CancellationToken ct)
    {
        var options = request.Options is not { } input ? null! : new CodeSearchOptions { PageSize = input.PageSize, SnippetBytes = input.SnippetBytes,
            MaximumFileBytes = input.MaximumFileBytes, MaxRangesPerHit = input.MaxRangesPerHit, IncludeDiagnostics = input.IncludeDiagnostics,
            DeadlineMilliseconds = input.DeadlineMilliseconds, MaximumWorkUnits = input.MaximumWorkUnits, SymbolSnippetBytes = input.SymbolSnippetBytes };
        return new() { Page = await flow.RunAsync(new() { Text = request.Query ?? "", Scope = request.Scope, Options = options,
            Continuation = request.Continuation, History = request.History }, (scope, frozen) =>
            Plan(CodeQueryParser.Parse(request.Query ?? ""), scope, frozen, symbols), ct) };
    }

    // The plan of a parsed query: symbol lookup for type:symbol, the repository names for type:repo, otherwise the engine's Search.
    internal static SearchFlowPlan Plan(ParsedCodeQuery parsed, SearchScope? scope, CodeSearchOptions options, SymbolLookup symbols)
    {
        options = parsed.Options.Apply(options);
        var plan = new SearchFlowPlan { Qualifiers = parsed.Scope, ResultType = parsed.ResultType, SelectRepository = parsed.SelectRepository,
            CaseMode = parsed.CaseMode, ContinuationKind = ReadContinuationKind.Search, Options = options };
        if (parsed.Symbol is { } symbol)
            return plan with { Direct = async (previous, token) =>
            {
                var result = await symbols.PageAsync(new()
                {
                    Name = symbol.Name, Match = symbol.Match, CaseSensitive = symbol.CaseSensitive, Kind = symbol.Kind, Scope = scope,
                    Options = options with
                    {
                        ResultType = null,
                        MaxRangesPerHit = null,
                        SnippetBytes = options.SymbolSnippetBytes ?? options.SnippetBytes,
                        SymbolSnippetBytes = null,
                    },
                }, previous, token, parsed.Scope, symbol.PathRegex is null ? null : (symbol.CaseSensitive ? "" : "(?i)") + symbol.PathRegex, symbol.Language,
                    symbol.Words is { } words ? new() { Words = { words }, Phrase = symbol.Phrase } : null);
                return (Page(result.Response) with { DeclarationTotals = result.Totals }, result.Next);
            } };
        if (parsed.ResultType == CodeResultType.Repository)
            return plan with { Local = (read, previous, effective) => RepositoryNameSearch.Page(parsed, scope, read, previous, effective) };
        var query = CodeQueryMapping.Map(parsed.Query, scope?.Directory);
        return plan with { Strategy = effective => new TreeSearch(query, effective, scope, parsed.Scope) };
    }

    private static CodeSearchPage Page(LookupCodeSymbolsResponse page) => new()
    {
        Status = page.Status, ResultType = CodeResultType.Symbol,
        Results = page.Matches.Select(x => (CodeSearchResult)new CodeSymbolSearchResult
            { Source = x.Source, Status = x.Status, Path = x.Path, Snippet = x.Snippet, Symbol = x.Symbol, Language = x.Language }).ToArray(),
        Execution = page.Execution, Repositories = page.Repositories, Coverage = page.Coverage, Scope = page.Scope,
        ScopeReduced = page.ScopeReduced, OutputTruncated = page.OutputTruncated, RepositoryTable = page.RepositoryTable
    };
}
