namespace Corfedo.Features.Search.Query;

/// <summary>
/// Pattern: a term written as a filter. Node: a node of the engine query. Modifier: a whole-query option, at most once and
/// never negated. Scope: a whole-query repository selection the Gateway resolves. Option: a whole-query read option (page size or
/// deadline) like a modifier, which search text takes out without deciding how it runs.
/// </summary>
public enum CodeQueryFilterRole { Pattern, Node, Modifier, Scope, Option }

/// <summary>A filter of the Sourcegraph keyword syntax, or a Corfedo extension, with its aliases and values.</summary>
public sealed record CodeQueryFilter
{
    public required string Name { get; init; }
    public required IReadOnlyList<string> Aliases { get; init; }
    public required CodeQueryFilterRole Role { get; init; }
    public required string Values { get; init; }
    public required string Meaning { get; init; }

    public bool Negatable => Role is not (CodeQueryFilterRole.Modifier or CodeQueryFilterRole.Option);
}

/// <summary>The search grammar's filter table; the parser and the channel descriptions follow it.</summary>
public static class CodeQuerySyntax
{
    public static IReadOnlyList<CodeQueryFilter> Filters { get; } =
    [
        Filter("content", ["c"], CodeQueryFilterRole.Pattern, "literal, \"phrase\" or /regex/", "content, like a bare term"),
        Filter("file", ["f", "path"], CodeQueryFilterRole.Node, "regex", "file path"),
        Filter("language", ["lang", "l"], CodeQueryFilterRole.Node, "language name or alias", "file language"),
        Filter("sym", [], CodeQueryFilterRole.Node, "regex", "declared symbol name"),
        Filter("kind", [], CodeQueryFilterRole.Node, "function|method|constructor|class|interface|struct|enum|variable|property|constant|type|module|trait|macro|resource",
            "declared symbol kind; with sym:, that symbol's kind"),
        Filter("case", [], CodeQueryFilterRole.Modifier, "yes|no", "case-sensitive matching"),
        Filter("type", [], CodeQueryFilterRole.Modifier, "file|path|repo|symbol", "result type"),
        Filter("patterntype", [], CodeQueryFilterRole.Modifier, "keyword|standard|literal|regexp", "pattern interpretation"),
        Filter("select", [], CodeQueryFilterRole.Modifier, "repo|symbol|symbol.<kind>", "repositories containing matches, or symbols like type:symbol, of one kind"),
        Filter("count", [], CodeQueryFilterRole.Option, "number|all", "results per page, up to the largest page"),
        Filter("timeout", [], CodeQueryFilterRole.Option, "duration such as 30s, at most 60s", "search deadline, up to the server's ceiling"),
        Filter("repo", ["r"], CodeQueryFilterRole.Scope, "regex", "canonical repository name"),
        Filter("org", [], CodeQueryFilterRole.Scope, "namespace", "repository namespace"),
        Filter("context", [], CodeQueryFilterRole.Scope, "saved context name", "saved repository context"),
        Filter("depends_on", [], CodeQueryFilterRole.Scope, "ecosystem/package[@constraint]", "dependency"),
        Filter("affected_by", [], CodeQueryFilterRole.Scope, "advisory id", "security advisory"),
        Filter("archived", [], CodeQueryFilterRole.Scope, "yes|no|only", "archived repositories"),
        Filter("fork", [], CodeQueryFilterRole.Scope, "yes|no|only", "forked repositories"),
        Filter("visibility", [], CodeQueryFilterRole.Scope, "any|public|private", "repository visibility"),
    ];

    private static CodeQueryFilter Filter(string name, IReadOnlyList<string> aliases, CodeQueryFilterRole role, string values, string meaning) =>
        new() { Name = name, Aliases = aliases, Role = role, Values = values, Meaning = meaning };

    private const string Revision = "Corfedo searches the one indexed revision of each repository";
    private const string Commits = "Corfedo has no commit or diff search";

    // Recognized Sourcegraph filters without Corfedo support, with the reason; the parser names them instead of searching them as text.
    public static IReadOnlyDictionary<string, string> Unsupported { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["rev"] = Revision, ["revision"] = Revision, ["branch"] = Revision, ["b"] = Revision,
        ["author"] = Commits, ["committer"] = Commits, ["before"] = Commits, ["after"] = Commits, ["message"] = Commits, ["msg"] = Commits,
    };

    private static readonly Dictionary<string, CodeQueryFilter> ByName =
        Filters.SelectMany(filter => filter.Aliases.Prepend(filter.Name).Select(name => (name, filter))).ToDictionary(x => x.name, x => x.filter, StringComparer.Ordinal);

    public static CodeQueryFilter? Find(string name) => ByName.GetValueOrDefault(name);
}
