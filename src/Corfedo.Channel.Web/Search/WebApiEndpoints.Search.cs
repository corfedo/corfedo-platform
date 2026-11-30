using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Web;

public static partial class WebApiEndpoints
{
    // Search page and code browser routes. Search scope and filters arrive in the query text; the browser never sends a typed SearchScope.
    private static void MapSearch(RouteGroupBuilder secured)
    {
        var search = secured.MapGroup("/search");
        search.MapPost("/code", SearchCode).WithName("browserSearchCode");
        search.MapPost("/tally", TallyCode).WithName("browserTallyCode");
        search.MapGet("/file", ReadFile).WithName("browserReadFile");
        search.MapGet("/tree", ListTree).WithName("browserListCodeTree");
        search.MapGet("/symbols", ListSymbols).WithName("browserListFileSymbols");
        search.MapGet("/symbols/lookup", LookupSymbols).WithName("browserLookupSymbols");
        search.MapGet("/completions", CompleteCode).WithName("browserCompleteCode");
        search.MapGet("/history", SearchHistory).WithName("browserSearchHistory");
        search.MapPost("/history/{entryId:guid}/remove", RemoveSearchHistory).WithName("browserRemoveSearchHistory");
        search.MapPost("/history/clear", ClearSearchHistory).WithName("browserClearSearchHistory");
    }

    // Excerpt bytes per file: room for the engine's ten chunks of a few lines each, which the page shows three at a time.
    private const int SnippetBytes = 4096;
    // Symbol rows show the declaration's name, kind and line; the preview reads the file.
    private const int SymbolSnippetBytes = 0;

    private static SearchHistoryRecording Recording(bool record) => record ? SearchHistoryRecording.ExplicitSubmission : SearchHistoryRecording.Disabled;

    private static async Task<Ok<BrowserCodeSearchPage>> SearchCode(BrowserCodeSearch request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new SearchCodeRequest { Query = request.Query, Options = new() { IncludeDiagnostics = request.IncludeDiagnostics,
            SnippetBytes = SnippetBytes, SymbolSnippetBytes = SymbolSnippetBytes }, Continuation = request.Continuation, History = Recording(request.RecordHistory) }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSearchMapping.Page(result.Page));
    }

    // The counts and facets of a search page, which the search's pages do not carry.
    private static async Task<Ok<BrowserCodeTallyResult>> TallyCode(BrowserCodeTally request, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new TallyCodeRequest { Query = request.Query }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSearchMapping.Tally(result));
    }

    // Without a start line the read begins at the top of the file; an omitted end line reads to the file end.
    private static async Task<Ok<BrowserSourceFile>> ReadFile(string repositoryId, string path, string? revision, uint? startLine,
        uint? endLine, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        if (endLine is not null && startLine is null) throw new OperationFailure(FailureCode.InvalidArgument, "An end line requires a start line.");
        var result = await gateway.InvokeAsync(new ReadCodeFileRequest { File = new() { RepositoryId = BrowserMapping.Revision(repositoryId), Path = path, Revision = revision },
            Lines = startLine is { } start ? new() { Start = start, End = endLine } : null }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSearchMapping.File(result));
    }

    // An omitted directory lists the repository root; an omitted revision reads the published build.
    private static async Task<Ok<BrowserCodeTree>> ListTree(string repositoryId, string? directory, string? revision, int? pageSize,
        string? continuation, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListCodeTreeRequest { Repository = new() { RepositoryId = BrowserMapping.Revision(repositoryId), Revision = revision },
            Directory = directory ?? "", PageSize = pageSize, Continuation = continuation }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSearchMapping.Tree(result));
    }

    private static async Task<Ok<BrowserFileSymbols>> ListSymbols(string repositoryId, string path, string? revision, int? pageSize,
        string? continuation, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListCodeSymbolsRequest { File = new() { RepositoryId = BrowserMapping.Revision(repositoryId), Path = path, Revision = revision },
            PageSize = pageSize, Continuation = continuation }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSearchMapping.Symbols(result));
    }

    // Exact, case-sensitive name matches in one repository: the code browser's go to definition.
    private static async Task<Ok<BrowserSymbolLookup>> LookupSymbols(string repositoryId, string name, int? limit, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new LookupCodeSymbolsRequest { Name = name, Match = SymbolNameMatch.Exact,
            Scope = new() { Repositories = [new RepositoryIdSelector { RepositoryId = BrowserMapping.Revision(repositoryId) }] }, Options = new() { PageSize = limit } },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSearchMapping.Lookup(result));
    }

    // Completions across the actor's repositories, or in one repository's published build (the code browser's go to file).
    private static async Task<Ok<BrowserCodeCompletions>> CompleteCode(BrowserCodeCompletionField field, string prefix, bool? caseSensitive,
        int? limit, string? repositoryId, HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new CompleteCodeRequest { Field = BrowserSearchMapping.Input<CodeCompletionField>(field), Prefix = prefix,
            CaseSensitive = caseSensitive ?? false, Limit = limit,
            Scope = repositoryId is null ? null : new() { Repositories = [new RepositoryIdSelector { RepositoryId = BrowserMapping.Revision(repositoryId) }] } },
            WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserCodeCompletions { Status = BrowserSearchMapping.As<BrowserCodeSearchStatus>(result.Status),
            Suggestions = result.Suggestions, Paths = result.Paths, HasMore = result.HasMore });
    }

    private static async Task<Ok<BrowserSearchHistory>> SearchHistory(HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ListSearchHistoryRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(BrowserSearchMapping.History(result));
    }

    private static async Task<Ok<BrowserSearchHistoryRemoved>> RemoveSearchHistory(Guid entryId, HttpContext context,
        [FromKeyedServices(PlatformRole.Web)] IGateway gateway, CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new RemoveSearchHistoryRequest { EntryId = entryId }, WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserSearchHistoryRemoved { Removed = result.Removed });
    }

    private static async Task<Ok<BrowserSearchHistoryRemoved>> ClearSearchHistory(HttpContext context, [FromKeyedServices(PlatformRole.Web)] IGateway gateway,
        CancellationToken cancellationToken)
    {
        var result = await gateway.InvokeAsync(new ClearSearchHistoryRequest(), WebApiSecurity.Authority(context), cancellationToken);
        return TypedResults.Ok(new BrowserSearchHistoryRemoved { Removed = result.Removed });
    }
}
