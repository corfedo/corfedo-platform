namespace Corfedo.Tools;

/// <summary>
/// When to use each catalog tool and the rules every catalog tool follows, in the words a model reads: Corfedo AI's system prompt and the
/// MCP server's instructions render the lines of the tools they offer.
/// </summary>
public static class ToolGuidance
{
    /// <summary>
    /// One line per catalog tool saying when to use it, in catalog order; get_security_finding and get_advisory are named in the lines of
    /// list_security_findings and list_advisories.
    /// </summary>
    public static IReadOnlyList<(string Tool, string Line)> Lines { get; } =
    [
        (ToolCatalog.ListRepositories, "To see the repositories you can read, or to find one by name, use list_repositories. You do not need it before searching."),
        (ToolCatalog.SearchCode, "To find where something is implemented, handled or configured, use search_code with a description or the identifiers you know; it returns the most relevant files first. To match exact text, put it in double quotes, for example \"PlatformComposition\" (inside quotes, \\\" is a quote and other backslashes are literal); to match a pattern, write a regular expression between slashes, for example /Require\\w+/. Combine words, quoted texts and patterns with uppercase AND, OR and NOT, for example \"retry\" OR \"backoff\". To search only the repositories that use a package or are affected by an advisory, add depends_on:ecosystem/package, for example depends_on:nuget/Npgsql, optionally with a version constraint such as depends_on:npm/lodash@<4.17.21 or @>=2.0.0,<2.17.1, or affected_by: with the advisory ID to the query. To leave out files or repositories, prefix a filter with -, for example -file:\\.md$ or -repo:axios/axios."),
        (ToolCatalog.FindUsages, "To find where an identifier is used, such as the callers of a method or the code that creates a type, use find_usages with its exact name. It finds the name in code, not in comments or strings, and does not resolve it to one declaration: it marks the repositories that declare their own symbol of that name, so narrow with repositories to follow one declaration. It does not search files in languages without a parser; search_code with the name in double quotes finds the text there."),
        (ToolCatalog.ReadFile, "To see what code does, use read_file. Read the lines that matter before you rely on them or cite them."),
        (ToolCatalog.ListTree, "To see how a repository or directory is organised, use list_tree."),
        (ToolCatalog.ListDependencies, "To see which packages and versions a repository uses, use list_dependencies."),
        (ToolCatalog.FindPackage, "To find which repositories use a package, which versions of it, and where, use find_package. It covers every repository you can read; do not list them again with search_code. Direct means a manifest declares the package, not that code imports it; to find the imports, search the import text. To see every package of an ecosystem, give the ecosystem alone, such as terraform/."),
        (ToolCatalog.ListSecurityFindings, "To see which vulnerabilities affect the repositories, a repository or a package, use list_security_findings; get_security_finding explains one finding."),
        (ToolCatalog.ListAdvisories, "To look up security advisories by ID, title or package, use list_advisories; get_advisory returns one advisory in full."),
    ];

    /// <summary>How calls combine and continue, for every catalog tool; the rules name no tool.</summary>
    public const string Mechanics = """
        Call independent tools in parallel.
        To see more results of a call, pass the continuation its result ends with. Repeating a call with the same query returns the same results.
        Name repositories as results show them, for example github.com/owner/name. owner/name or name alone also work when only one repository you can read has that name.
        Results carry a short commit revision. When you continue from a result, pass its revision, so all evidence refers to one version. Without a revision, tools read the current version.
        """;

    /// <summary>The lines of the offered tools, in catalog order.</summary>
    public static IEnumerable<string> For(IReadOnlySet<string> offered) => Lines.Where(x => offered.Contains(x.Tool)).Select(x => x.Line);
}
