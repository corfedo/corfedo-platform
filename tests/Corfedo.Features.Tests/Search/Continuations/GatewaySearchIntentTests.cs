using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Search.Execution;
using Corfedo.Features.Search.Query;

namespace Corfedo.Features.Tests.Search.Continuations;

[Trait("Category", "Unit")]
public sealed class GatewaySearchIntentTests
{
    // Reordering or repeating set-valued selectors preserves intent; omitted includes and explicit includes remain different inputs.
    [Fact]
    public void Canonical_sets_resume_without_changing_scope_semantics()
    {
        var scope = new SearchScope { Repositories = [Id(2), Id(1)], ExcludedRepositories = [Id(3)] };
        var state = Capture(scope);
        SearchIntent.RequireMatch(state, SearchIntent.Hash(Query(), Options(), scope with { Repositories = [Id(1), Id(2), Id(1)] }, []));
        AssertMismatch(state, Query(), Options(), null, []);
        AssertMismatch(Capture(null), Query(), Options(), new() { Repositories = [] }, []);
    }

    // Every content option, selector source, exclusion, context and directory input belongs to the continuation; any change rejects resumption.
    [Theory]
    [InlineData("query")] [InlineData("case")] [InlineData("page")] [InlineData("snippet")] [InlineData("ranges")]
    [InlineData("file_limit")] [InlineData("include")] [InlineData("exclude")] [InlineData("context")] [InlineData("directory")]
    [InlineData("qualifier")] [InlineData("qualified_context")] [InlineData("excluded_context")] [InlineData("organization")] [InlineData("metadata")]
    [InlineData("dependency")] [InlineData("dependency_version")] [InlineData("excluded_dependency")] [InlineData("advisory")] [InlineData("excluded_advisory")]
    public void Changed_query_options_or_scope_cannot_reuse_the_token(string change)
    {
        var scope = new SearchScope { Repositories = [Id(1)], ExcludedRepositories = [Id(3)], ContextIds = [Context],
            Directory = new() { RepositoryId = 1, Prefix = "src" } };
        var dependency = new DependencyScopeQualifier { Ecosystem = "npm", Package = "react", VersionConstraint = "^19" };
        var advisory = new AdvisoryScopeQualifier { Identifier = "GHSA-aaaa-aaaa-aaaa" };
        ScopeClause[] qualifiers = [new ContextScopeQualifier { Name = "owned" }, dependency, advisory];
        var state = Capture(scope, qualifiers); var query = Query(); var options = Options();
        switch (change)
        {
            case "query": query.Literal.Text = "different"; break;
            case "case": query.Literal.CaseMode = CaseMode.Yes; break;
            case "page": options.PageSize++; break;
            case "snippet": options.SnippetBytes++; break;
            case "ranges": options.MaxRangesPerHit = 7; break;
            case "file_limit": options.MaxFileBytes++; break;
            case "include": scope = scope with { Repositories = [Id(2)] }; break;
            case "exclude": scope = scope with { ExcludedRepositories = [] }; break;
            case "context": scope = scope with { ContextIds = [] }; break;
            case "directory": scope = scope with { Directory = scope.Directory! with { Prefix = "tests" } }; break;
            case "qualifier": qualifiers = [new RepositoryScopeQualifier { Selector = new() { Pattern = "owned" } }]; break;
            case "qualified_context": qualifiers = [new ContextScopeQualifier { Name = "other" }]; break;
            case "excluded_context": qualifiers = [new ContextScopeQualifier { Name = "owned", Excluded = true }]; break;
            case "organization": qualifiers = [.. qualifiers, new OrganizationScopeQualifier { Namespace = "corfedo" }]; break;
            case "metadata": qualifiers = [.. qualifiers, new RepositoryMetadataScopeQualifier { Field = RepositoryMetadataField.Fork, Value = "no" }]; break;
            case "dependency": qualifiers = [qualifiers[0], dependency with { Package = "preact" }, advisory]; break;
            case "dependency_version": qualifiers = [qualifiers[0], dependency with { VersionConstraint = null }, advisory]; break;
            case "excluded_dependency": qualifiers = [qualifiers[0], dependency with { Excluded = true }, advisory]; break;
            case "advisory": qualifiers = [qualifiers[0], dependency, advisory with { Identifier = "CVE-2026-0001" }]; break;
            case "excluded_advisory": qualifiers = [qualifiers[0], dependency, advisory with { Excluded = true }]; break;
        }
        AssertMismatch(state, query, options, scope, qualifiers);
    }

    // A union of scopes and the same qualifiers as separate clauses select different repositories, so their tokens differ; the order of
    // clauses and alternatives does not matter.
    [Fact]
    public void Scope_unions_hash_apart_from_their_qualifiers_as_clauses()
    {
        var union = CodeQueryParser.Parse("x (repo:a or repo:b)").Scope;
        Assert.Single(union);
        AssertMismatch(Capture(null, union), Query(), Options(), null, CodeQueryParser.Parse("x repo:a repo:b").Scope);
        SearchIntent.RequireMatch(Capture(null, union), Capture(null, CodeQueryParser.Parse("x (repo:b or repo:a)").Scope));
        SearchIntent.RequireMatch(Capture(null, CodeQueryParser.Parse("x org:c (repo:a or repo:b)").Scope),
            Capture(null, CodeQueryParser.Parse("x (repo:b or repo:a) org:c").Scope));
    }

    private static readonly Guid Context = Guid.Parse("734efc7e-2a91-4420-aabe-e1d6341feaa7");
    private static RepositoryIdSelector Id(long id) => new() { RepositoryId = id };
    private static SearchAst Query() => CodeQueryMapping.Map(new CodeLiteral { Text = "needle" });
    private static SearchOptions Options() => new() { PageSize = 20, SnippetBytes = 512, MaxFileBytes = 1024 * 1024 };
    private static byte[] Capture(SearchScope? scope, IReadOnlyList<ScopeClause>? qualifiers = null) =>
        SearchIntent.Hash(Query(), Options(), scope, qualifiers ?? []);
    private static void AssertMismatch(byte[] state, SearchAst query, SearchOptions options, SearchScope? scope, IReadOnlyList<ScopeClause> qualifiers) =>
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => SearchIntent.RequireMatch(state, SearchIntent.Hash(query, options, scope, qualifiers))).Code);
}
