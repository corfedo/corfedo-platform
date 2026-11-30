using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Repositories;
using Corfedo.Contracts.Search;
using Corfedo.Features.Search.Query;

namespace Corfedo.Features.Tests.Search.Query;

[Trait("Category", "Unit")]
public sealed class SearchSyntaxParityTests
{
    public enum Parity { Same, Difference, Foreign }

    // The example queries of the Sourcegraph (1–23), Sourcebot (24–34) and Zoekt (35–40) documentation, with the query tree the search
    // grammar makes of them or the error. Same: as Sourcegraph's keyword syntax. Difference: a documented difference, such as bare words
    // read as one text node or a filter Corfedo does not support. Foreign: another tool's dialect, which keeps the Corfedo meaning.
    public static TheoryData<int, Parity, string, string> Examples => new()
    {
        { 1, Parity.Difference, "foo bar",
            "(text \"foo bar\")" },
        { 2, Parity.Same, "\"foo bar\"",
            "\"foo bar\"" },
        { 3, Parity.Same, "\"foo \\\"bar\\\"\"",
            "\"foo \"bar\"\"" },
        { 4, Parity.Same, "/foo.*bar/",
            "/foo.*bar/" },
        { 5, Parity.Same, "foo OR bar",
            "(or (text \"foo\") (text \"bar\"))" },
        { 6, Parity.Difference, "patterntype:regexp foo bar",
            "(and /foo/ /bar/)" },
        { 7, Parity.Difference, "repo:^github\\.com/sourcegraph/sourcegraph$@v3.14.0 mux",
            "error: repo:…@revision is not supported: Corfedo searches the one indexed revision of each repository. To search for the text, quote it: \"repo:…@…\"." },
        { 8, Parity.Difference, "file:\\.js$ -file:test http",
            "(and file:/\\.js$/ (not file:/test/) (text \"http\"))" },
        { 9, Parity.Same, "repo:sourcegraph content:\"repo:sourcegraph\"",
            "\"repo:sourcegraph\"; scope repo:sourcegraph" },
        { 10, Parity.Same, "file:Dockerfile alpine -content:alpine:latest",
            "(and file:/Dockerfile/ (text \"alpine\") (not \"alpine:latest\"))" },
        { 11, Parity.Difference, "lang:go not file:main.go panic",
            "(and lang:go (not file:/main.go/) (text \"panic\"))" },
        { 12, Parity.Same, "panic NOT ever",
            "(and (text \"panic\") (not (text \"ever\")))" },
        { 13, Parity.Difference, "a and b or c and d",
            "(text \"a and b or c and d\")" },
        { 14, Parity.Difference, "file:main.c char c or (int i and int j)",
            "(and file:/main.c/ (text \"char c or int i and int j\"))" },
        { 15, Parity.Same, "repo:foo repo:bar",
            "*; scope repo:foo repo:bar" },
        { 16, Parity.Same, "repo:docker OR repo:registry",
            "*; scope (or repo:docker repo:registry)" },
        { 17, Parity.Same, "content:\"query with OR\"",
            "\"query with OR\"" },
        { 18, Parity.Difference, "repo:sourcegraph ((Github case:yes) or (organisation case:no))",
            "error: Case, type, pattern type and select options apply to the whole query; use them outside parentheses, without negation." },
        { 19, Parity.Same, "repo:sourcegraph case:yes (Github or (case:no organisation))",
            "error: Case, type, pattern type and select options apply to the whole query; use them outside parentheses, without negation." },
        { 20, Parity.Same, "type:symbol zoektSearch select:symbol.function",
            "symbol Contains zoektSearch kind Function; type Symbol" },
        { 21, Parity.Same, "fork:yes repo:sourcegraph",
            "*; scope fork:yes repo:sourcegraph" },
        { 22, Parity.Difference, "repo:has.path(\\.py) file:Dockerfile pip",
            "error: repo:has.* predicates are not supported. To search for the text, quote it: \"repo:has.…\"." },
        { 23, Parity.Same, "(context:release1 OR context:release2 OR context:release3) someTerribleBug",
            "(text \"someTerribleBug\"); scope (or context:release1 context:release2 context:release3)" },
        { 24, Parity.Foreign, "foo bar",
            "(text \"foo bar\")" },
        { 25, Parity.Foreign, "\"foo bar\"",
            "\"foo bar\"" },
        { 26, Parity.Foreign, "\"foo \\\"bar\\\"\"",
            "\"foo \"bar\"\"" },
        { 27, Parity.Foreign, "patterntype:regexp \"foo bar\"",
            "\"foo bar\"" },
        { 28, Parity.Foreign, "-file:test\\.ts$",
            "error: NOT must be a direct operand of a positively anchored AND." },
        { 29, Parity.Foreign, "-repo:^web/.*",
            "*; scope -repo:^web/.*" },
        { 30, Parity.Foreign, "foo (bar or baz)",
            "(text \"foo bar or baz\")" },
        { 31, Parity.Foreign, "-(foo) bar",
            "(and (not (text \"foo\")) (text \"bar\"))" },
        { 32, Parity.Foreign, "sym:\\bmain\\b",
            "SymbolName:/\\bmain\\b/" },
        { 33, Parity.Foreign, "rev:feature/ -rev:feature/a foo",
            "error: The rev: filter is not supported: Corfedo searches the one indexed revision of each repository. To search for the text, quote it: \"rev:…\"." },
        { 34, Parity.Foreign, "rev:* repo:A \"error message\"",
            "error: The rev: filter is not supported: Corfedo searches the one indexed revision of each repository. To search for the text, quote it: \"rev:…\"." },
        { 35, Parity.Foreign, "content:\"foo\\\"bar\"",
            "\"foo\"bar\"" },
        { 36, Parity.Foreign, "type:repo foo or bar",
            "(and \"foo\" \"or\" \"bar\"); type Repository" },
        { 37, Parity.Foreign, "(sym:MyFunction)",
            "SymbolName:/MyFunction/" },
        { 38, Parity.Foreign, "content:test (lang:python or lang:javascript)",
            "(and \"test\" (or lang:python lang:javascript))" },
        { 39, Parity.Foreign, "public:yes archived:no fork:no",
            "(text \"public:yes\"); scope archived:no fork:no" },
        { 40, Parity.Foreign, "meta.license:Apache-.*",
            "(text \"meta.license:Apache-.*\")" },
    };

    [Theory]
    [MemberData(nameof(Examples))]
    public void Documented_examples_parse_as_recorded(int example, Parity parity, string text, string grep)
    {
        Assert.True(example is >= 1 and <= 40 && (parity == Parity.Foreign) == (example > 23));
        Assert.Equal(grep, Grep(text));
    }

    // context:global is every repository, as in Sourcegraph: it narrows nothing alone or in a union, cannot be excluded, and no saved
    // context takes its name.
    [Fact]
    public void Context_global_is_every_repository()
    {
        Assert.Equal("(text \"x\")", Grep("x Context:GLOBAL"));
        Assert.Equal("*; scope repo:a", Grep("(context:global or repo:b) repo:a"));
        Assert.StartsWith("error: -context:global would leave out every repository", Grep("x NOT context:global"));
        Assert.Equal("*", Grep("context:global"));
        foreach (var name in new[] { "global", "Global" })
            Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => SavedContextRules.Name(name)).Code);
        SavedContextRules.Name("global services");
    }

    // The limit of 32 scope qualifiers counts what remains after context:global drops a filter or a union, so order does not matter. A union
    // itself still has at most 32 alternatives.
    [Fact]
    public void Context_global_adds_nothing_to_the_scope_limit_wherever_it_stands()
    {
        var full = string.Join(' ', Enumerable.Range(0, 32).Select(x => $"repo:r{x}"));
        foreach (var global in new[] { "context:global", "(context:global or repo:a or repo:b)" })
        {
            Assert.DoesNotContain("error", Grep($"x {global} {full}"));
            Assert.DoesNotContain("error", Grep($"x {full} {global}"));
        }
        Assert.Equal("error: At most 32 scope qualifiers are allowed.", Grep($"x {full} repo:extra"));
        Assert.Equal("error: At most 32 scope qualifiers are allowed.", Grep($"x {full} (repo:a or repo:b)"));
        var union = string.Join(" or ", Enumerable.Range(0, 32).Select(x => $"repo:r{x}").Prepend("context:global"));
        Assert.Equal("error: At most 32 scope qualifiers are allowed.", Grep($"x ({union})"));
    }

    internal static string Grep(string text)
    {
        ParsedCodeQuery parsed;
        try
        {
            parsed = CodeQueryParser.Parse(text);
            if (parsed.ResultType is CodeResultType.File or CodeResultType.Path) CodeQueryMapping.Map(parsed.Query);
        }
        catch (OperationFailure error) { return "error: " + error.Message; }
        var parts = new List<string> { parsed.Symbol is { } symbol ? $"symbol {symbol.Match} {symbol.Name}{(symbol.Kind is { } kind ? " kind " + kind : "")}" : Node(parsed.Query) };
        if (parsed.ResultType != CodeResultType.File) parts.Add("type " + parsed.ResultType);
        if (parsed.CaseMode == CodeCaseMode.Yes) parts.Add("case yes");
        if (parsed.Scope.Count != 0) parts.Add("scope " + Scope(parsed.Scope));
        return string.Join("; ", parts);
    }

    private static string Scope(IReadOnlyList<ScopeClause> clauses) => string.Join(' ', clauses.Select(clause => clause.Alternatives.Count == 1
        ? Qualifier(clause.Alternatives[0]) : $"(or {string.Join(' ', clause.Alternatives.Select(Qualifier))})"));

    private static string Qualifier(CodeScopeQualifier qualifier) => (qualifier.Excluded ? "-" : "") + qualifier switch
    {
        RepositoryScopeQualifier repository => "repo:" + repository.Selector.Pattern,
        ContextScopeQualifier context => "context:" + context.Name,
        OrganizationScopeQualifier organization => "org:" + organization.Namespace,
        RepositoryMetadataScopeQualifier metadata => metadata.Field.ToString().ToLowerInvariant() + ":" + metadata.Value,
        _ => qualifier.ToString()!
    };

    private static string Node(CodeQuery query) => query switch
    {
        MatchAllCode => "*",
        CodeText text => $"(text \"{text.Text}\")",
        CodeLiteral { Field: CodeQueryField.Content } literal => $"\"{literal.Text}\"",
        CodeLiteral literal => $"{literal.Field}:\"{literal.Text}\"",
        CodeRegex { Field: CodeQueryField.Content } regex => $"/{regex.Pattern}/",
        CodeRegex { Field: CodeQueryField.Path } regex => $"file:/{regex.Pattern}/",
        CodeRegex regex => $"{regex.Field}:/{regex.Pattern}/",
        CodeFilter { Filter: CodeFilterKind.Language } language => "lang:" + language.Text,
        CodeFilter filter => $"{filter.Filter}:{filter.Text}",
        AllCode all => $"(and {string.Join(' ', all.Children.Select(Node))})",
        AnyCode any => $"(or {string.Join(' ', any.Children.Select(Node))})",
        NotCode not => $"(not {Node(not.Inner)})",
        _ => query.ToString()!
    };
}
