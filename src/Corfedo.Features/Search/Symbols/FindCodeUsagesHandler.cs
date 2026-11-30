using System.Diagnostics;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.History;
using Corfedo.Features.Search.Reads;
using Corfedo.Features.Search.Scope;
using Corfedo.Runtime.Security;

namespace Corfedo.Features.Search.Symbols;

/// <summary>
/// Uses of one identifier through the search flow with <see cref="UsageSearch"/>, and the declarations of the name from symbol lookup:
/// on the first page the most relevant declarations and how many repositories declare the name, on every page which repositories of
/// the results declare it. The first page's lookup runs beside the usage search; when it does not cover the page's repositories, a
/// lookup in those repositories follows within the rest of the request's deadline. Each read has the request's work allowance.
/// </summary>
public sealed class FindCodeUsagesHandler(SearchFlow flow, SymbolLookup symbols, ReadExecutionOptions limits)
    : IOperationHandler<FindCodeUsagesRequest, FindCodeUsagesResponse>
{
    public async ValueTask<FindCodeUsagesResponse> Handle(FindCodeUsagesRequest request, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var options = request.Options ?? throw Invalid("Usage search options are required.");
        if (options.ResultType is not null || options.SymbolSnippetBytes is not null)
            throw Invalid("A usage search returns file matches without symbol snippets.");
        if (!UsageSearch.Identifier(request.Name ?? ""))
            throw Invalid("A usage search takes one identifier of letters, digits, _ and $, not starting with a digit, of at most 256 bytes.");
        var qualifiers = Qualifiers(request.ScopeQuery);
        var language = request.Language is null ? null : CodeLanguages.Resolve(request.Language);
        var lookup = request.Continuation is null ? symbols.ExecuteAsync(Lookup(request.Name!, request.Scope, options, 256), ct, qualifiers) : null;
        var usages = flow.RunAsync(new() { Kind = GatewayReadCompletedKind.Usages, Scope = request.Scope,
            Options = options, Continuation = request.Continuation, History = SearchHistoryRecording.Disabled }, (scope, _) =>
        {
            var path = SearchScopeResolution.DirectoryFilter(scope?.Directory)?.Text;
            if (request.PathRegex is not null)
            {
                if (path is not null) throw Invalid("A path regular expression cannot be combined with a directory scope.");
                path = request.PathRegex;
            }

            return new() { Qualifiers = qualifiers, ContinuationKind = ReadContinuationKind.Usages,
                Strategy = effective => UsageSearch.Create(request.Name!, path, language, effective, scope, qualifiers) };
        }, ct).AsTask();
        // Both complete before either's failure surfaces, so no lookup outlives the operation.
        await Task.WhenAll(lookup is null ? [usages] : [usages, lookup]);
        var page = usages.Result;
        var declared = lookup?.Result;
        var repositories = page.Results.OfType<CodeFileSearchResult>().Select(x => x.Source.RepositoryId).Distinct().ToArray();
        var deadline = ReadBudget.Deadline(limits, options.DeadlineMilliseconds);
        var remaining = (int)(deadline - Stopwatch.GetElapsedTime(started)).TotalMilliseconds;
        var covering = declared is { Status: CodeSearchStatus.Complete, HasMore: false } ? declared
            : repositories.Length == 0 || remaining < 1 ? null
            : await symbols.ExecuteAsync(Lookup(request.Name!, new() { Repositories = [.. repositories.Select(x => new RepositoryIdSelector { RepositoryId = x })] },
                options with { DeadlineMilliseconds = remaining }, 0), ct);
        var declaring = covering?.Matches.Select(x => x.Source.RepositoryId).ToHashSet() ?? [];
        return new()
        {
            Page = page, Declarations = declared?.Matches.Take(FindCodeUsagesResponse.MaximumDeclarations).ToArray() ?? [],
            DeclaringRepositories = declared?.Matches.Select(x => x.Source.RepositoryId).Distinct().Count(),
            DeclaringRepositoriesExact = declared is { Status: CodeSearchStatus.Complete, HasMore: false },
            DeclaringPageRepositories = [.. repositories.Where(declaring.Contains)],
            DeclaringPageRepositoriesExact = repositories.Length == 0 || covering is { Status: CodeSearchStatus.Complete, HasMore: false }
        };
    }

    // Exact, case-sensitive declarations of the name, the lookup's own budget taken from the request's.
    private static LookupCodeSymbolsRequest Lookup(string name, SearchScope? scope, CodeSearchOptions options, int snippetBytes) => new()
    {
        Name = name, Match = SymbolNameMatch.Exact, CaseSensitive = true, Scope = scope,
        Options = new() { PageSize = FindCodeUsagesResponse.DeclarationLookupLimit, SnippetBytes = snippetBytes, MaximumFileBytes = options.MaximumFileBytes,
            DeadlineMilliseconds = options.DeadlineMilliseconds, MaximumWorkUnits = options.MaximumWorkUnits }
    };

    // Scope qualifiers only, read with the search grammar: the text's tree is the match-all node and it sets no option or result type.
    private static IReadOnlyList<ScopeClause> Qualifiers(string? text)
    {
        if (text is null) return [];
        var parsed = CodeQueryParser.Parse(text);
        if (parsed.Query is not MatchAllCode || parsed.ResultType != CodeResultType.File || parsed.SelectRepository || parsed.Options != new CodeQueryOptions())
            throw Invalid("The usage search scope takes scope qualifiers only, such as depends_on: and affected_by:; use the language and path for files.");
        return parsed.Scope;
    }

    private static OperationFailure Invalid(string message) => new(FailureCode.InvalidArgument, message);
}
