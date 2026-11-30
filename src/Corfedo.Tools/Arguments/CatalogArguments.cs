using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace Corfedo.Tools.Arguments;

// The arguments of the catalog's tools. Their JSON Schemas are generated from these records, and tool calls are read back into them by
// ToolArguments; constraints DataAnnotations cannot express are validated where the call is executed.

public sealed record ListRepositoriesArguments
{
    [Description("Text the repository name contains; every repository you can read when omitted."), StringLength(256)]
    public string? Query { get; init; }
    [Description("The continuation of an earlier result, to fetch its next page.")]
    public string? Continuation { get; init; }
}

public sealed record SearchCodeArguments
{
    [Description("What to find: a description or identifiers, text in double quotes such as \"PlatformComposition\" (inside quotes, \\\" is a quote and other backslashes are literal), or a regular expression between slashes such as /Require\\w+/. Quoted text and patterns match exactly. Uppercase AND, OR and NOT combine words, quoted texts, patterns and filters, such as \"retry\" OR \"backoff\". Add file: with a path regular expression to limit paths, or case:yes to match the case of quoted text and patterns. Scope filters joined by OR in parentheses, such as (depends_on:npm/axios OR depends_on:npm/got), match any of them. Filters Corfedo does not support, such as rev: or author:, are errors; quote them to search the text. depends_on:ecosystem/package, such as depends_on:nuget/Npgsql, optionally with a version constraint after @ such as depends_on:npm/lodash@<4.17.21 or @>=2.0.0,<2.17.1 (a bare version is exact, , joins conditions and || alternatives), and affected_by: with an advisory ID such as affected_by:GHSA-xxxx-xxxx-xxxx limit the search to the repositories that depend on the package or are affected by the advisory. A filter prefixed with - leaves out what it matches, such as -file:\\.md$; select:repo returns the repositories with matches instead of files."), StringLength(1000, MinimumLength = 1)]
    public required string Query { get; init; }
    [Description("Repository names to search, as results show them or as owner/name or name; a name with * or ? is a glob over the whole owner/name without the forge host, such as acme/* or *-sdk; a plain name also matches by name alone. All repositories you can read when omitted, the same as *."), MaxLength(20)]
    public string[]? Repositories { get; init; }
    [Description("Maximum number of results; 10 when omitted."), Range(1, SearchLimits.MaximumHits)]
    public int? Limit { get; init; }
    [Description("The continuation of an earlier result, to fetch its next page.")]
    public string? Continuation { get; init; }
}

public sealed record FindUsagesArguments
{
    [Description("The identifier whose uses to find, exactly as code writes it, such as ParseConfig or max_retries: letters, digits, _ and $; case matters."),
     StringLength(256, MinimumLength = 1)]
    public required string Name { get; init; }
    [Description("Repository names to search, as results show them or as owner/name or name; a name with * or ? is a glob over the whole owner/name without the forge host, such as acme/* or *-sdk; a plain name also matches by name alone. All repositories you can read when omitted."), MaxLength(20)]
    public string[]? Repositories { get; init; }
    [Description("Only the repositories that depend on a package or are affected by an advisory, as in search_code: depends_on:ecosystem/package with an optional @version constraint, such as depends_on:npm/lodash, or affected_by: with an advisory ID."),
     StringLength(1000, MinimumLength = 1)]
    public string? Scope { get; init; }
    [Description("Only files of this language, such as typescript or python."), StringLength(64, MinimumLength = 1)]
    public string? Language { get; init; }
    [Description("Only files whose path matches this regular expression, such as ^src/ or _test\\.go$."), StringLength(256, MinimumLength = 1)]
    public string? Path { get; init; }
    [Description("Maximum number of files with uses; 10 when omitted."), Range(1, SearchLimits.MaximumHits)]
    public int? Limit { get; init; }
    [Description("The continuation of an earlier result, with the other arguments of that call, to fetch its next page.")]
    public string? Continuation { get; init; }
}

public sealed record ReadFileArguments
{
    [Description("The repository name, as results show it or as owner/name or name."), StringLength(1024, MinimumLength = 1)]
    public required string Repository { get; init; }
    [Description("The file path, relative to the repository root."), StringLength(1024, MinimumLength = 1)]
    public required string Path { get; init; }
    [Description("The revision of the result you continue from; the serving revision when omitted."), StringLength(64, MinimumLength = 7)]
    public string? Revision { get; init; }
    [Description("The first line to read."), Range(1, int.MaxValue)]
    public int? StartLine { get; init; }
    [Description("The last line to read."), Range(1, int.MaxValue)]
    public int? EndLine { get; init; }
}

public sealed record ListTreeArguments
{
    [Description("The repository name, as results show it or as owner/name or name."), StringLength(1024, MinimumLength = 1)]
    public required string Repository { get; init; }
    [Description("The directory, relative to the repository root; the root when omitted."), StringLength(1024)]
    public string? Directory { get; init; }
    [Description("The revision of the result you continue from; the serving revision when omitted."), StringLength(64, MinimumLength = 7)]
    public string? Revision { get; init; }
    [Description("Maximum number of entries; 100 when omitted. A continuation needs the limit of the page it continues."), Range(1, TreeLimits.MaximumEntries)]
    public int? Limit { get; init; }
    [Description("The continuation of an earlier result, to fetch its next page.")]
    public string? Continuation { get; init; }
}

public sealed record ListDependenciesArguments
{
    [Description("The repository name, as results show it or as owner/name or name."), StringLength(1024, MinimumLength = 1)]
    public required string Repository { get; init; }
    [Description("Text the package name contains; every package when omitted."), StringLength(256, MinimumLength = 1)]
    public string? Query { get; init; }
    [Description("Maximum number of packages; 50 when omitted."), Range(1, RecordLimits.MaximumRecords)]
    public int? Limit { get; init; }
    [Description("The continuation of an earlier result, with the other arguments of that call, to fetch its next page.")]
    public string? Continuation { get; init; }
}

public sealed record FindPackageArguments
{
    [Description("The package name or the start of it, optionally as ecosystem/name, such as npm/lodash or pypi/requests, or an ecosystem alone, such as terraform/, to list its packages."),
     StringLength(520, MinimumLength = 1)]
    public required string Package { get; init; }
    [Description("Only the repositories using this installed version, declared requirement or action ref, as the versions show it."),
     StringLength(1024, MinimumLength = 1)]
    public string? Version { get; init; }
    [Description("Maximum number of rows or packages; 50 when omitted."), Range(1, RecordLimits.MaximumRecords)]
    public int? Limit { get; init; }
    [Description("The continuation of an earlier result, with the other arguments of that call, to fetch its next page of rows or packages.")]
    public string? Continuation { get; init; }
}

public enum SeverityArgument { Critical, High, Medium, Low, None, Unknown }

public enum FindingStateArgument { Open, Uncertain, Dismissed, Resolved }

public sealed record ListSecurityFindingsArguments
{
    [Description("Only this repository, by name as results show it or as owner/name or name."), StringLength(1024, MinimumLength = 1)]
    public string? Repository { get; init; }
    [Description("Only this package, as ecosystem/name, such as npm/lodash."), StringLength(520, MinimumLength = 3)]
    public string? Package { get; init; }
    [Description("Only findings of this advisory, by ID or alias, such as GHSA-xxxx-xxxx-xxxx or CVE-2024-12345."), StringLength(128, MinimumLength = 1)]
    public string? Advisory { get; init; }
    [Description("Only these severities."), MaxLength(6)]
    public SeverityArgument[]? Severities { get; init; }
    [Description("Only these states; open and uncertain when omitted."), MaxLength(4)]
    public FindingStateArgument[]? States { get; init; }
    [Description("Maximum number of findings; 50 when omitted."), Range(1, RecordLimits.MaximumRecords)]
    public int? Limit { get; init; }
    [Description("The continuation of an earlier result, to fetch its next page.")]
    public string? Continuation { get; init; }
}

public sealed record GetSecurityFindingArguments
{
    [Description("The repository name, as results show it or as owner/name or name."), StringLength(1024, MinimumLength = 1)]
    public required string Repository { get; init; }
    [Description("The finding number, as results show it after finding."), Range(1, long.MaxValue)]
    public required long Finding { get; init; }
}

public sealed record ListAdvisoriesArguments
{
    [Description("The start of an advisory ID or alias, or text its title contains."), StringLength(256, MinimumLength = 1)]
    public string? Query { get; init; }
    [Description("Only advisories for this package, as ecosystem/name, such as npm/lodash, whether or not they affect your repositories."),
     StringLength(520, MinimumLength = 3)]
    public string? Package { get; init; }
    [Description("Only these severities."), MaxLength(6)]
    public SeverityArgument[]? Severities { get; init; }
    [Description("Only advisories with unresolved findings in your repositories.")]
    public bool? Affected { get; init; }
    [Description("Maximum number of advisories; 50 when omitted."), Range(1, RecordLimits.MaximumRecords)]
    public int? Limit { get; init; }
    [Description("The continuation of an earlier result, to fetch its next page.")]
    public string? Continuation { get; init; }
}

public sealed record GetAdvisoryArguments
{
    [Description("The advisory ID or an alias, such as GHSA-xxxx-xxxx-xxxx or CVE-2024-12345."), StringLength(128, MinimumLength = 1)]
    public required string Advisory { get; init; }
}

public static class RecordLimits
{
    // Records per page: a record line is about 25–55 tokens, so a full page stays within a few thousand.
    public const int DefaultRecords = 50, MaximumRecords = 100;
}

public static class SearchLimits
{
    public const int DefaultHits = 10, MaximumHits = 20;
    // Excerpt bytes per search hit: the engine fills them with windows of two context lines around matches, in file order.
    public const int SnippetBytes = 2048;
}

public static class TreeLimits
{
    // Tree entries per page: a text entry is a name and a size, so a full page stays near a thousand tokens.
    public const int DefaultEntries = 100, MaximumEntries = 200;
}
