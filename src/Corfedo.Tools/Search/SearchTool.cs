using System.Globalization;
using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Tools.Arguments;
using Corfedo.Tools.Records;
using Corfedo.Tools.Text;

namespace Corfedo.Tools.Search;

/// <summary>search_code over the search operation.</summary>
internal static class SearchTool
{
    public static async Task<ToolResult> SearchAsync(IGateway gateway, SearchCodeArguments arguments, InvocationAuthority authority,
        CancellationToken cancellationToken)
    {
        var response = await gateway.InvokeAsync(new SearchCodeRequest
        {
            Query = arguments.Query,
            Scope = Scope(arguments.Repositories),
            Continuation = arguments.Continuation,
            Options = new() { PageSize = arguments.Limit ?? SearchLimits.DefaultHits, SnippetBytes = SearchLimits.SnippetBytes }
        }, authority, cancellationToken);

        return Page(response.Page);
    }

    internal static ToolOutput Page(CodeSearchPage page)
    {
        var hits = page.Results.Select(Hit).ToArray();
        var (status, causes) = Coverage(page);
        // The depends_on: packages matched in each repository, which every hit record of that repository carries.
        var dependencies = page.RepositoryTable
            .Where(x => x.Dependencies.Count > 0)
            .ToDictionary(
                x => x.Repository,
                x => (IReadOnlyList<SearchDependency>)[.. x.Dependencies.Select(d => new SearchDependency
                {
                    Package = d.Value,
                    Installed = d.Installed,
                    Declared = d.Declared
                })],
                StringComparer.Ordinal);

        return new()
        {
            ResultCount = hits.Length,
            Items = [.. hits.Select(x => x.Item)],
            Render = keys => ToolText.Search(
                [.. hits.Select((hit, index) => hit.Content(keys?[index]))],
                Status(status, causes),
                page.Continuation,
                Dependencies(page),
                page.UnsearchedTexts),
            Record = refs => new SearchCodeResult
            {
                Status = page.Status,
                Causes = causes,
                Hits = [.. hits.Select((hit, index) =>
                    hit.Record(refs[index]) is var record && dependencies.TryGetValue(record.Repository, out var packages)
                        ? record with { Dependencies = packages }
                        : record)],
                Continuation = page.Continuation
            }
        };
    }

    // A name with * or ? is a glob over the whole owner/name; other names resolve as repository names do, by their trailing segments too.
    internal static SearchScope? Scope(string[]? repositories) => repositories is null ? null : new()
    {
        Repositories = [.. repositories.Distinct(StringComparer.OrdinalIgnoreCase).Select(x => x.IndexOfAny(['*', '?']) >= 0
            ? (RepositorySelector)new RepositoryGlobSelector { Pattern = x }
            : new RepositoryNameSelector { Name = x })]
    };

    /// <summary>
    /// Per repository with depends_on: matches, each qualifier value with its matched installed versions or its declared ranges:
    /// "nuget/npgsql 8.0.3, 7.0.1; npm/lodash declared ^4.17.0".
    /// </summary>
    internal static Dictionary<string, string> Dependencies(CodeSearchPage page) => page.RepositoryTable
        .Where(x => x.Dependencies.Count > 0)
        .ToDictionary(
            x => x.Repository,
            x => string.Join("; ", x.Dependencies.Select(d => d.Installed.Count > 0
                ? $"{d.Value} {string.Join(", ", d.Installed)}"
                : $"{d.Value} declared {string.Join(", ", d.Declared)}")),
            StringComparer.Ordinal);

    internal sealed record PageHit
    {
        public required ToolItem Item { get; init; }
        public required Func<string?, ToolText.Hit> Content { get; init; }
        public required Func<string, SearchHit> Record { get; init; }
    }

    internal static PageHit Hit(CodeSearchResult result) => result switch
    {
        CodeFileSearchResult file => FileHit(file),
        CodeSymbolSearchResult symbol => SymbolHit(symbol),
        CodeRepositorySearchResult repository => new()
        {
            Item = new()
            {
                Kind = ToolItemKind.Repository,
                RepositoryId = repository.RepositoryId,
                Repository = repository.Repository
            },
            Content = key => new() { Cite = key, Repository = repository.Repository },
            Record = reference => new()
            {
                Ref = reference,
                Repository = repository.Repository,
                Excerpts = [],
                MoreMatches = false
            }
        },
        _ => throw new InvalidOperationException($"Unknown search result {result.GetType().Name}.")
    };

    private static PageHit FileHit(CodeFileSearchResult file)
    {
        var chunks = file.ContentMatch?.Chunks ?? [];

        return new()
        {
            Item = new()
            {
                Kind = ToolItemKind.Source,
                RepositoryId = file.Source.RepositoryId,
                Repository = file.Source.Repository,
                Revision = file.Source.Revision,
                Path = file.Path,
                Lines = [.. chunks.SelectMany(x => Revisions.Range(Revisions.Lines(x.Lines)))]
            },
            Content = key => new()
            {
                Cite = key,
                Repository = file.Source.Repository,
                Revision = Revisions.Short(file.Source.Revision),
                Title = file.Path,
                Excerpts = [.. chunks.Select(x => new ToolText.Lines
                {
                    Start = (int)x.Lines.Start,
                    Text = x.Content,
                    Matched = Matched(x),
                    CutBefore = x.CutBefore,
                    CutAfter = x.CutAfter
                })],
                Truncated = file.ContentMatch?.ChunksTruncated == true
            },
            Record = reference => new()
            {
                Ref = reference,
                Repository = file.Source.Repository,
                Revision = Revisions.Short(file.Source.Revision),
                Path = file.Path,
                Excerpts = [.. chunks.Select(x => new SearchExcerpt
                {
                    StartLine = (int)x.Lines.Start,
                    EndLine = (int)Math.Max(x.Lines.Start, x.Lines.End),
                    Text = x.Content,
                    MatchedLines = [.. Matched(x).Order()]
                })],
                MoreMatches = file.ContentMatch?.ChunksTruncated == true
            }
        };
    }

    private static PageHit SymbolHit(CodeSymbolSearchResult symbol)
    {
        var (start, end) = Revisions.Lines(symbol.Symbol?.Lines);

        return new()
        {
            // A symbol's item is the file that declares it.
            Item = symbol.Path is { } path
                ? new()
                {
                    Kind = ToolItemKind.Source,
                    RepositoryId = symbol.Source.RepositoryId,
                    Repository = symbol.Source.Repository,
                    Revision = symbol.Source.Revision,
                    Path = path,
                    Lines = Revisions.Range(start, end)
                }
                : new()
                {
                    Kind = ToolItemKind.Repository,
                    RepositoryId = symbol.Source.RepositoryId,
                    Repository = symbol.Source.Repository
                },
            Content = key => new()
            {
                Cite = key,
                Repository = symbol.Source.Repository,
                Revision = Revisions.Short(symbol.Source.Revision),
                // The path and the declaration, whichever the result has.
                Title = string.Join(' ', new[]
                    {
                        symbol.Path,
                        symbol.Symbol is { } declared ? $"({declared.Kind.ToString().ToLowerInvariant()} {declared.Name})" : null
                    }
                    .Where(x => x is not null)) is { Length: > 0 } title ? title : null,
                // A declaration preview without a final line break ends inside its last line.
                Excerpts = symbol.Snippet is { Length: > 0 } snippet
                    ? [new() { Start = start ?? 1, Text = snippet, CutAfter = !snippet.EndsWith('\n') }]
                    : []
            },
            Record = reference => new()
            {
                Ref = reference,
                Repository = symbol.Source.Repository,
                Revision = Revisions.Short(symbol.Source.Revision),
                Path = symbol.Path,
                Symbol = symbol.Symbol is { } declared
                    ? new() { Kind = declared.Kind.ToString().ToLowerInvariant(), Name = declared.Name }
                    : null,
                Excerpts = symbol.Snippet is { Length: > 0 } text ? [Snippet(start ?? 1, text)] : [],
                MoreMatches = false
            }
        };
    }

    // A snippet's last line is its first plus the line breaks within it; a final line break ends the last line.
    private static SearchExcerpt Snippet(int start, string text) => new()
    {
        StartLine = start,
        EndLine = start + text.TrimEnd('\n').Count(x => x == '\n'),
        Text = text,
        MatchedLines = []
    };

    /// <summary>
    /// The lines of a chunk's highlights: the chunk's first line plus the line breaks in the chunk before each highlight's first and last
    /// byte. Highlights outside the chunk are ignored.
    /// </summary>
    internal static IReadOnlySet<int> Matched(CodeSourceChunk chunk)
    {
        var lines = new HashSet<int>();
        if (chunk.Highlights.Count == 0)
            return lines;

        var content = Encoding.UTF8.GetBytes(chunk.Content);
        foreach (var highlight in chunk.Highlights)
        {
            if (highlight.End > (ulong)content.Length || highlight.Start > highlight.End)
                continue;

            var start = (int)highlight.Start;
            var last = Math.Max(start, (int)highlight.End - 1);
            var first = (int)chunk.Lines.Start + content.AsSpan(0, start).Count((byte)'\n');
            var final = first + content.AsSpan(start, last - start).Count((byte)'\n');
            for (var line = first; line <= final; line++)
                lines.Add(line);
        }

        return lines;
    }

    /// <summary>
    /// The page status with what made it partial: the number of repositories per coverage failure (a scope can hold thousands, so they are
    /// counted, not named), the reasons the engine stopped early, and the requested names, globs, repo: patterns, saved contexts and org:
    /// owners that matched nothing. The repositories a depends_on: or affected_by: qualifier left out follow as causes per qualifier,
    /// counted by reason in the Web page's words; the status word describes engine coverage, so they do not change it.
    /// </summary>
    internal static string Status(CodeSearchPage page)
    {
        var (status, causes) = Coverage(page);
        return Status(status, causes);
    }

    internal static string Status(string status, IReadOnlyList<string> causes) =>
        causes.Count == 0 ? status : $"{status} ({string.Join("; ", causes)})";

    // The status word and its causes, which the text joins and the record lists.
    internal static (string Status, string[] Causes) Coverage(CodeSearchPage page)
    {
        var status = page.Status.ToString().ToLowerInvariant();
        List<string> causes = [];

        // Repositories not searched, counted per failure.
        var unavailable = page.Repositories.Where(x => x.State == SearchCoverageState.Unavailable).ToArray();
        if (unavailable.Length > 0)
            causes.Add(
                $"{unavailable.Length.ToString(CultureInfo.InvariantCulture)} of {page.Coverage.Total.ToString(CultureInfo.InvariantCulture)} repositories not searched: "
                + string.Join(", ", unavailable
                    .GroupBy(x => x.Failure)
                    .OrderByDescending(x => x.Count())
                    .Select(x => $"{x.Count().ToString(CultureInfo.InvariantCulture)} {(x.Key == SearchCoverageFailure.None ? "unavailable" : Words(x.Key.ToString()))}")));

        // The merge can also drop results under byte pressure without an engine reason.
        var reasons = (page.Execution?.PartialReasons ?? [])
            .Concat(page.Repositories.SelectMany(x => x.PartialReasons))
            .Concat(page.OutputTruncated ? [SearchPartialReason.OutputTruncated] : [])
            .Distinct()
            .ToArray();
        if (page.Coverage.Partial > 0 && reasons.Length == 0)
            causes.Add($"{page.Coverage.Partial.ToString(CultureInfo.InvariantCulture)} repositories searched in part");
        causes.AddRange(reasons.Select(x => Words(x.ToString())));

        // Requested names and globs that matched nothing.
        var selections = (page.Scope?.Ignored ?? []).OfType<IgnoredRepositorySelection>().ToArray();
        var ignored = selections.Select(x => x.Selector).ToArray();
        var unmatched = ignored.OfType<RepositoryNameSelector>().Select(x => x.Name).ToArray();
        if (unmatched.Length > 0)
            causes.Add($"no repository you can read is named {string.Join(", ", unmatched)}; use list_repositories to find its name");
        var globs = ignored.OfType<RepositoryGlobSelector>().Select(x => x.Pattern).ToArray();
        if (globs.Length > 0)
            causes.Add($"no repository you can read matches the glob {string.Join(", ", globs)}; a glob matches the whole owner/name, such as acme/*");

        // A repo:, context: or org: filter that selects nothing, which in a union of scopes leaves the other alternatives searched.
        var regexes = selections.Where(x => x.Selector is RepositoryRegexSelector)
            .Select(x => $"{(x.Excluded ? "-" : "")}repo:{((RepositoryRegexSelector)x.Selector).Pattern}").ToArray();
        if (regexes.Length > 0)
            causes.Add($"{string.Join(", ", regexes)} matched no repository you can read; use list_repositories to find its name");
        // Tools take contexts only by name in the query, so each entry has its name.
        var contexts = (page.Scope?.Ignored ?? []).OfType<IgnoredContextSelection>().Where(x => x.Name is not null)
            .Select(x => $"{(x.Excluded ? "-" : "")}context:{x.Name}").ToArray();
        if (contexts.Length > 0)
            causes.Add($"{string.Join(", ", contexts)} matched no saved context you can read");
        var organizations = (page.Scope?.Ignored ?? []).OfType<IgnoredOrganizationSelection>()
            .Select(x => $"{(x.Excluded ? "-" : "")}org:{x.Namespace}").ToArray();
        if (organizations.Length > 0)
            causes.Add($"{string.Join(", ", organizations)} matched no repository you can read; org: takes the exact owner, such as acme for acme/api");

        // Repositories each depends_on: or affected_by: qualifier left out, counted per reason.
        foreach (var qualifier in (page.Scope?.Exclusions ?? []).GroupBy(x => (x.Qualifier, x.Negated, x.Value)))
        {
            var total = qualifier.Sum(x => x.Repositories);
            causes.Add($"{(qualifier.Key.Negated ? "-" : "")}{qualifier.Key.Qualifier}:{qualifier.Key.Value} left out {Repositories(total)}: "
                + string.Join(", ", qualifier.OrderByDescending(x => x.Repositories).Select(x =>
                    $"{x.Repositories.ToString(CultureInfo.InvariantCulture)} {ExclusionReason(qualifier.Key.Qualifier, x.Reason)}")));
        }

        return (status, [.. causes]);
    }

    private static string Repositories(int count) =>
        $"{count.ToString(CultureInfo.InvariantCulture)} {(count == 1 ? "repository" : "repositories")}";

    private static string ExclusionReason(string qualifier, ScopeExclusionReason reason) => (qualifier, reason) switch
    {
        ("affected_by", ScopeExclusionReason.NotAnalysed) => "not scanned for vulnerabilities",
        ("affected_by", ScopeExclusionReason.Uncertain) => "with an uncertain advisory match",
        ("affected_by", ScopeExclusionReason.NoAccess) => "without security access",
        (_, ScopeExclusionReason.NotAnalysed) => "not analyzed for dependencies",
        (_, ScopeExclusionReason.Uncertain) => "with a version the constraint cannot check",
        (_, ScopeExclusionReason.NoAccess) => "without dependency access",
        _ => "cannot be decided"
    };

    // An enum member name in lowercase words: NotIndexed is "not indexed".
    internal static string Words(string name) =>
        string.Concat(name.Select((c, i) => char.IsUpper(c) && i > 0 ? " " + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));
}
