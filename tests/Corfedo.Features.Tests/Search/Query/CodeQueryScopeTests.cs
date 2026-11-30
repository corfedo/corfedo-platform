using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Query;

namespace Corfedo.Features.Tests.Search.Query;

[Trait("Category", "Unit")]
public sealed class CodeQueryScopeTests
{
    // Scope filters become typed Gateway scope, negated with - or not, while only content operands reach the engine AST.
    [Fact]
    public void Scope_filters_are_lifted_out_of_the_content_tree()
    {
        var parsed = CodeQueryParser.Parse("repo:auth r:api$ -repo:testing.* not repo:legacy org:corfedo -org:team/old context:\"Backend services\" " +
            "-context:archive depends_on:npm/react@>=18.2 affected_by:CVE-2026-1234 archived:only fork:no -visibility:public lang:csharp (sym:Read or sym:Write)");
        Assert.Collection(parsed.Scope,
            x => Assert.Equal(new RepositoryScopeQualifier { Selector = new() { Pattern = "auth" } }, x),
            x => Assert.Equal(new RepositoryScopeQualifier { Selector = new() { Pattern = "api$" } }, x),
            x => Assert.Equal(new RepositoryScopeQualifier { Selector = new() { Pattern = "testing.*" }, Excluded = true }, x),
            x => Assert.Equal(new RepositoryScopeQualifier { Selector = new() { Pattern = "legacy" }, Excluded = true }, x),
            x => Assert.Equal(new OrganizationScopeQualifier { Namespace = "corfedo" }, x),
            x => Assert.Equal(new OrganizationScopeQualifier { Namespace = "team/old", Excluded = true }, x),
            x => Assert.Equal(new ContextScopeQualifier { Name = "Backend services" }, x),
            x => Assert.Equal(new ContextScopeQualifier { Name = "archive", Excluded = true }, x),
            x => Assert.Equal(new DependencyScopeQualifier { Ecosystem = "npm", Package = "react", VersionConstraint = ">=18.2" }, x),
            x => Assert.Equal(new AdvisoryScopeQualifier { Identifier = "CVE-2026-1234" }, x),
            x => Assert.Equal(new RepositoryMetadataScopeQualifier { Field = RepositoryMetadataField.Archived, Value = "only" }, x),
            x => Assert.Equal(new RepositoryMetadataScopeQualifier { Field = RepositoryMetadataField.Fork, Value = "no" }, x),
            x => Assert.Equal(new RepositoryMetadataScopeQualifier { Field = RepositoryMetadataField.Visibility, Value = "public", Excluded = true }, x));
        var ast = CodeQueryMapping.Map(parsed.Query); Assert.Equal(2, ast.AndNode.Children.Count);
        Assert.Equal("csharp", ast.AndNode.Children[0].Filter.Language);
        // Both symbol names are equivalent as literals (G15).
        Assert.Equal(new[] { "Read", "Write" }, ast.AndNode.Children[1].OrNode.Children.Select(x => x.Literal.Text));
    }

    // A scope-only query, including an exclude-only query, has a MatchAll content AST; scope resolution still decides admission.
    [Theory]
    [InlineData("repo:owner/name")] [InlineData("-repo:owner")] [InlineData("not repo:owner")] [InlineData("context:\"Backend services\"")]
    [InlineData("depends_on:npm/react")] [InlineData("affected_by:GHSA-1234-abcd-5678")] [InlineData("org:corfedo")] [InlineData("archived:only")]
    [InlineData("repo:owner/name and -repo:owner/tests context:Backend")]
    public void Scope_only_input_is_match_all_with_explicit_scope(string text)
    {
        var parsed = CodeQueryParser.Parse(text); Assert.IsType<MatchAllCode>(parsed.Query); Assert.NotEmpty(parsed.Scope);
    }

    // Every scope filter is forbidden inside parentheses or in an alternative of OR, except in a run of filters that leads or trails a
    // top-level OR and so applies to the whole expression; the error explains that scope applies to the whole query. A lowercase or
    // beside a bare word is a word.
    [Theory]
    [InlineData("repo:a")] [InlineData("-repo:a")] [InlineData("context:a")] [InlineData("org:a")] [InlineData("fork:no")]
    [InlineData("depends_on:npm/react")] [InlineData("affected_by:CVE-2026-1234")]
    public void Scope_filters_apply_only_to_the_whole_query(string qualifier)
    {
        foreach (var text in new[] { $"({qualifier})", $"foo AND ({qualifier})", $"{qualifier} OR foo", $"foo OR {qualifier}", $"foo {qualifier} OR bar",
            $"foo OR {qualifier} bar", $"({qualifier} and foo)" })
        {
            var error = Assert.Throws<OperationFailure>(() => CodeQueryMapping.Map(CodeQueryParser.Parse(text).Query));
            Assert.Equal(FailureCode.InvalidArgument, error.Code); Assert.Contains("Scope applies to the whole query", error.Message);
        }
        foreach (var text in new[] { $"foo OR bar {qualifier}", $"{qualifier} foo OR bar and baz", $"foo OR (bar baz) {qualifier}" })
        {
            var parsed = CodeQueryParser.Parse(text);
            Assert.Single(parsed.Scope); Assert.IsType<AnyCode>(parsed.Query);
        }
        Assert.Equal("or foo", Assert.IsType<CodeText>(CodeQueryParser.Parse($"{qualifier} or foo").Query).Text);
        Assert.Equal("foo or", Assert.IsType<CodeText>(CodeQueryParser.Parse($"foo or {qualifier}").Query).Text);
    }

    // Quoted scope values decode escapes, while quoted filter-looking content and colons stay literal content.
    [Fact]
    public void Quoting_preserves_scope_values_and_literal_content()
    {
        var parsed = CodeQueryParser.Parse("repo:\"a b:c\" context:\"A \\\"quoted\\\" context\" \"repo:literal\" content:\"https://host/a:b\"");
        Assert.Equal("a b:c", Assert.IsType<RepositoryScopeQualifier>(parsed.Scope[0].Alternatives[0]).Selector.Pattern);
        Assert.Equal("A \"quoted\" context", Assert.IsType<ContextScopeQualifier>(parsed.Scope[1].Alternatives[0]).Name);
        var content = Assert.IsType<AllCode>(parsed.Query); Assert.Equal("repo:literal", Assert.IsType<CodeLiteral>(content.Children[0]).Text);
        Assert.Equal("https://host/a:b", Assert.IsType<CodeLiteral>(content.Children[1]).Text);
    }

    // Scoped package names and quoted version ranges remain typed text for the dependency scope resolver.
    [Theory]
    [InlineData("depends_on:npm/@scope/package", "@scope/package", null)]
    [InlineData("depends_on:npm/@scope/package@^2", "@scope/package", "^2")]
    [InlineData("depends_on:\"npm/react@>=18 <20\"", "react", ">=18 <20")]
    [InlineData("depends_on:npm/react@<1||>=2", "react", "<1||>=2")]
    [InlineData("depends_on:npm/react@[1.0,2.0),[3.0,)", "react", "[1.0,2.0),[3.0,)")]
    [InlineData("(a or b) depends_on:npm/react@(,1.0]", "react", "(,1.0]")]
    [InlineData("depends_on:\"npm/react@>= 2.0.0, < 2.17.1\"", "react", ">= 2.0.0, < 2.17.1")]
    [InlineData("depends_on:npm/symfony@^6.4@stable", "symfony", "^6.4@stable")]
    [InlineData("depends_on:npm/@scope/package@^2@beta", "@scope/package", "^2@beta")]
    public void Dependency_input_preserves_package_and_constraint(string text, string package, string? version)
    {
        var dependency = Assert.IsType<DependencyScopeQualifier>(CodeQueryParser.Parse(text).Scope.SelectMany(x => x.Alternatives).Single(x => x is DependencyScopeQualifier));
        Assert.Equal("npm", dependency.Ecosystem); Assert.Equal(package, dependency.Package); Assert.Equal(version, dependency.VersionConstraint);
    }

    // Every declared lowercase symbol kind maps to the published filter, including inside or/not positions allowed for content filters.
    [Fact]
    public void Kind_uses_the_existing_symbol_filter_contract()
    {
        foreach (var kind in Enum.GetValues<CodeSymbolKind>().Where(x => x != CodeSymbolKind.Impl))
        {
            var ast = CodeQueryMapping.Map(CodeQueryParser.Parse($"word AND (kind:{kind.ToString().ToLowerInvariant()} OR Read) -kind:constant").Query);
            Assert.Equal((SymbolKind)kind, ast.AndNode.Children[1].OrNode.Children[0].Filter.SymbolKind);
            Assert.Equal(SymbolKind.Constant, ast.AndNode.Children[2].NotNode.Inner.Filter.SymbolKind);
        }
    }

    // Repository regexes run in linear time on the platform: backreferences and lookaround are rejected before scope resolution.
    [Theory]
    [InlineData("repo:(?=corfedo)")] [InlineData("repo:(?<!x)search")] [InlineData("repo:(a)\\1")] [InlineData("repo:[")]
    public void Repository_regexes_reject_backtracking_constructs(string text) =>
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse(text)).Code);

    // Malformed scope values fail before scope or engine execution.
    [Theory]
    [InlineData("repo:\"\"")] [InlineData("context:\"\"")] [InlineData("depends_on:npm/")] [InlineData("depends_on:react")]
    [InlineData("depends_on:npm/react@")] [InlineData("depends_on:\"npm/react@   \"")] [InlineData("archived:true")] [InlineData("fork:all")]
    [InlineData("visibility:internal")] [InlineData("kind:1")] [InlineData("case:true")] [InlineData("repo:a NOT content:tests")]
    public void Invalid_scope_values_are_rejected(string text) =>
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => CodeQueryMapping.Map(CodeQueryParser.Parse(text).Query)).Code);

    // A version constraint written without @ is reported with the corrected qualifier instead of naming no package.
    [Theory]
    [InlineData("depends_on:packagist/latte/latte>=3.1.7", "Versions go after @: depends_on:packagist/latte/latte@>=3.1.7")]
    [InlineData("-depends_on:npm/react^18", "Versions go after @: -depends_on:npm/react@^18")]
    [InlineData("depends_on:\"npm/react >=18 <20\"", "Versions go after @: depends_on:\"npm/react@>=18 <20\"")]
    [InlineData("depends_on:rubygems/rails~>7.1", "Versions go after @: depends_on:rubygems/rails@~>7.1")]
    [InlineData("depends_on:cargo/serde~1.0", "Versions go after @: depends_on:cargo/serde@~1.0")]
    public void Constraints_without_at_name_the_corrected_qualifier(string text, string message) =>
        Assert.Equal(message, Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse(text)).Message);

    // ~ inside a Go module path is part of the name.
    [Fact]
    public void Tilde_in_a_module_path_stays_in_the_name() =>
        Assert.Equal("example.com/~user/mod", Assert.IsType<DependencyScopeQualifier>(Assert.Single(ScopeClause.Leaves(CodeQueryParser.Parse("depends_on:go/example.com/~user/mod").Scope))).Package);

    // Scope selectors and content shape have independent finite bounds.
    [Fact]
    public void Qualifier_and_content_limits_remain_explicit()
    {
        string[] oversized = [string.Join(' ', Enumerable.Repeat("repo:a", 33)), "context:" + new string('a', 201), "repo:" + new string('a', 257),
            "org:" + new string('a', 513), "affected_by:" + new string('a', 257), "depends_on:npm/" + new string('a', 513), "/" + new string('a', 257) + "/",
            "file:" + new string('a', 257), "\"" + new string('a', 1025) + "\""];
        foreach (var text in oversized) Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => CodeQueryMapping.Map(CodeQueryParser.Parse(text).Query)).Code);
        Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse("word", (CodeCaseMode)42));
        Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse("word", resultType: (CodeResultType)42));
        var literals = Assert.IsType<AllCode>(CodeQueryParser.Parse("\"or\" \"-term\" \"/regex/\"").Query);
        Assert.Equal(3, literals.Children.Count);
    }
}
