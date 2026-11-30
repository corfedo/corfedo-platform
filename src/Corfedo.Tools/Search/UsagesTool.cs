using System.Globalization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Tools.Arguments;
using Corfedo.Tools.Records;
using Corfedo.Tools.Text;

namespace Corfedo.Tools.Search;

/// <summary>find_usages over the usage search operation. Its items are the declarations, then the files with uses.</summary>
internal static class UsagesTool
{
    public static async Task<ToolResult> FindAsync(IGateway gateway, FindUsagesArguments arguments, InvocationAuthority authority,
        CancellationToken cancellationToken)
    {
        var response = await gateway.InvokeAsync(new FindCodeUsagesRequest
        {
            Name = arguments.Name,
            Scope = SearchTool.Scope(arguments.Repositories),
            ScopeQuery = arguments.Scope,
            Language = arguments.Language,
            PathRegex = arguments.Path,
            Continuation = arguments.Continuation,
            Options = new() { PageSize = arguments.Limit ?? SearchLimits.DefaultHits, SnippetBytes = SearchLimits.SnippetBytes }
        }, authority, cancellationToken);

        return Page(arguments.Name, response);
    }

    internal static ToolOutput Page(string name, FindCodeUsagesResponse response)
    {
        var page = response.Page;
        var declarations = response.Declarations.Select(x => SearchTool.Hit(new CodeSymbolSearchResult
        {
            Source = x.Source,
            Status = x.Status,
            Path = x.Path,
            Snippet = x.Snippet,
            Symbol = x.Symbol,
            Language = x.Language
        })).ToArray();
        var uses = page.Results.Select(SearchTool.Hit).ToArray();
        var hits = declarations.Concat(uses).ToArray();
        var ids = response.DeclaringPageRepositories.ToHashSet();
        var declaring = page.Results.OfType<CodeFileSearchResult>().Where(x => ids.Contains(x.Source.RepositoryId)).Select(x => x.Source.Repository)
            .ToHashSet(StringComparer.Ordinal);
        var (status, causes) = SearchTool.Coverage(page);

        return new()
        {
            ResultCount = hits.Length,
            Items = [.. hits.Select(x => x.Item)],
            Render = keys => ToolText.Usages(name, SearchTool.Status(status, causes), Declared(response),
                [.. declarations.Select((hit, index) => hit.Content(keys?[index]))],
                [.. uses.Select((hit, index) => hit.Content(keys?[declarations.Length + index]))], declaring, response.DeclaringPageRepositoriesExact,
                page.Continuation),
            Record = refs => new FindUsagesResult
            {
                Status = page.Status,
                Causes = causes,
                DeclaringRepositories = response.DeclaringRepositories,
                DeclaringRepositoriesExact = response.DeclaringRepositoriesExact,
                Declarations = [.. declarations.Select((hit, index) => hit.Record(refs[index]))],
                Hits = [.. uses.Select((hit, index) => hit.Record(refs[declarations.Length + index]))],
                DeclaredIn = [.. declaring.Order(StringComparer.Ordinal)],
                DeclaredInExact = response.DeclaringPageRepositoriesExact,
                Continuation = page.Continuation
            }
        };
    }

    // How many repositories declare the name; null on a continuation page, which has no declarations.
    private static string? Declared(FindCodeUsagesResponse response) => response.DeclaringRepositories switch
    {
        null => null,
        0 => "none found",
        var count => $"{(response.DeclaringRepositoriesExact ? "" : "at least ")}{count.Value.ToString(CultureInfo.InvariantCulture)} "
            + (count == 1 ? "repository" : "repositories")
    };
}
