using Corfedo.Contracts.Repositories;
using Corfedo.Features.Search.State;
using System.Text.Json;
using System.Text.RegularExpressions;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Scope;

namespace Corfedo.Features.Tests.Search.Scope;

[Trait("Category", "Unit")]
public sealed class SearchScopeResolutionTests
{
    // Typed selectors and contexts union into the base set; positive query filters narrow it and exclusions remove repositories;
    // context membership never grants access to an absent repository.
    [Fact]
    public void Typed_scope_is_the_base_that_query_filters_narrow()
    {
        var contextId = Guid.NewGuid();
        var snapshot = Snapshot(4) with { Contexts = [new() { ContextId = contextId, Name = "Backend", Owner = SavedContextOwner.Personal, Revision = 7,
            RepositoryIds = [2, 3, 99] }] };
        var selected = SearchScopeResolution.Resolve(snapshot, new() { Repositories = [Id(1)], ContextIds = [contextId], ExcludedRepositories = [Id(2)] },
            CodeQueryParser.Parse("repo:owner/[1-3] -repo:owner/3 content:read").Scope);
        Assert.Equal([1L], selected.View.Included.Select(x => x.RepositoryId));
        Assert.Equal([2L, 3L], selected.View.Excluded.Select(x => x.RepositoryId));
        Assert.Empty(selected.View.Ignored);
        Assert.Equal(new SavedContextScopePin { ContextId = contextId, Revision = 7, Name = "Backend", Owner = SavedContextOwner.Personal },
            Assert.Single(selected.Contexts));
        Assert.Equal(new ResolvedScopeContext { ContextId = contextId, Name = "Backend", Owner = SavedContextOwner.Personal },
            Assert.Single(selected.Summary().Contexts));
        Assert.All(selected.View.Included.Concat(selected.View.Excluded), x => Assert.Equal("owner/" + x.RepositoryId, x.Name));
    }

    // Omitted and exclude-only scopes start from all authorized repositories; explicit empty include lists select nothing rather than broadening scope.
    [Fact]
    public void Omitted_exclude_only_and_explicit_empty_scopes_remain_distinct()
    {
        Assert.Equal(3, SearchScopeResolution.Resolve(Snapshot(3), null).View.Included.Count);
        Assert.Equal([1L, 3L], SearchScopeResolution.Resolve(Snapshot(3), new() { ExcludedRepositories = [Id(2)] }).View.Included.Select(x => x.RepositoryId));
        Assert.Equal([1L, 3L], SearchScopeResolution.Resolve(Snapshot(3), null, CodeQueryParser.Parse("-repo:owner/2").Scope).View.Included.Select(x => x.RepositoryId));
        foreach (var empty in new SearchScope[] { new() { Repositories = [] }, new() { ContextIds = [] }, new() { Repositories = [], ExcludedRepositories = [Id(2)] } })
            Assert.Empty(SearchScopeResolution.Resolve(Snapshot(3), empty).View.Included);
        Assert.Empty(SearchScopeResolution.Resolve(Snapshot(0), null).View.Included);
    }

    // A repository gone from its forge leaves the default scope and every name match, repo: regexes included; its ID, a saved context
    // and a directory addressed by ID still select it.
    [Fact]
    public void Gone_repositories_are_selected_only_by_id()
    {
        var contextId = Guid.NewGuid();
        var snapshot = Snapshot(3) with
        {
            Names = [.. Snapshot(3).Names.Select(x => x with { Gone = x.RepositoryId == 2 })],
            Contexts = [new() { ContextId = contextId, Name = "All", Owner = SavedContextOwner.Personal, Revision = 1, RepositoryIds = [1, 2, 3] }]
        };
        Assert.Equal([1L, 3L], SearchScopeResolution.Resolve(snapshot, null).View.Included.Select(x => x.RepositoryId));
        Assert.Equal([1L, 3L], SearchScopeResolution.Resolve(snapshot, null, CodeQueryParser.Parse("repo:owner/").Scope).View.Included.Select(x => x.RepositoryId));
        Assert.Equal([2L], SearchScopeResolution.Resolve(snapshot, new() { Repositories = [Id(2)] }).View.Included.Select(x => x.RepositoryId));
        Assert.Equal([1L, 2L, 3L], SearchScopeResolution.Resolve(snapshot, new() { ContextIds = [contextId] }).View.Included.Select(x => x.RepositoryId));
        Assert.Equal([2L], SearchScopeResolution.Resolve(snapshot, new() { Directory = new() { RepositoryId = 2, Prefix = "src" } })
            .View.Included.Select(x => x.RepositoryId));
    }

    // Unknown and inaccessible repository input is echoed only as ignored caller input; responses contain names solely from authorized metadata.
    [Fact]
    public void Ignored_entries_cannot_reveal_catalogue_membership()
    {
        var selected = SearchScopeResolution.Resolve(Snapshot(1), new() { Repositories = [Id(1), Id(99), Id(100)], ExcludedRepositories = [Id(101)] });
        Assert.Equal("owner/1", Assert.Single(selected.View.Included).Name);
        Assert.Collection(selected.View.Ignored,
            x => Assert.Equal(new IgnoredRepositorySelection { Selector = Id(99) }, x),
            x => Assert.Equal(new IgnoredRepositorySelection { Selector = Id(100) }, x),
            x => Assert.Equal(new IgnoredRepositorySelection { Selector = Id(101), Excluded = true }, x));
        foreach (var id in new[] { 99L, 100L })
        {
            var none = SearchScopeResolution.Resolve(Snapshot(1), new() { Repositories = [Id(id)] });
            Assert.Empty(none.View.Included); Assert.Equal(new IgnoredRepositorySelection { Selector = Id(id) }, Assert.Single(none.View.Ignored));
        }
    }

    // Overlapping successful selectors are not reported as ignored merely because another selector selected the same repository first.
    [Fact]
    public void Every_selector_match_is_accounted_for_without_duplicating_repositories()
    {
        var missingContext = Guid.NewGuid();
        var selected = SearchScopeResolution.Resolve(Snapshot(2), new() { Repositories = [Id(1), new RepositoryNameSelector { Name = "OWNER/1" },
            new RepositoryGlobSelector { Pattern = "owner/*" }], ContextIds = [missingContext], ExcludedRepositories = [Id(2), Id(2)] });
        Assert.Equal(1, Assert.Single(selected.View.Included).RepositoryId); Assert.Equal(2, Assert.Single(selected.View.Excluded).RepositoryId);
        Assert.Equal(missingContext, Assert.IsType<IgnoredContextSelection>(Assert.Single(selected.View.Ignored)).ContextId);
    }

    // Exact context names match case-insensitively; an unknown name is reported and matches nothing, and even a valid context cannot grant
    // repository access.
    [Fact]
    public void Context_names_resolve_a_usable_context()
    {
        var context = new OwnedRepositoryContext { ContextId = Guid.NewGuid(), Name = "Backend", Owner = SavedContextOwner.Personal, Revision = 3,
            RepositoryIds = [2, 90] };
        var snapshot = Snapshot(2) with { Contexts = [context] };
        var named = SearchScopeResolution.Resolve(snapshot, null, CodeQueryParser.Parse("context:BACKEND").Scope);
        Assert.Equal([2L], named.View.Included.Select(x => x.RepositoryId));
        Assert.Equal(new SavedContextScopePin { ContextId = context.ContextId, Revision = 3, Name = "Backend", Owner = SavedContextOwner.Personal },
            Assert.Single(named.Contexts));
        Assert.Equal([1L], SearchScopeResolution.Resolve(snapshot, null, CodeQueryParser.Parse("-context:backend").Scope).View.Included.Select(x => x.RepositoryId));
        var none = SearchScopeResolution.Resolve(snapshot, new() { Repositories = [Id(1)] }, CodeQueryParser.Parse("context:missing").Scope);
        Assert.Empty(none.View.Included);
        Assert.Equal(new IgnoredContextSelection { Name = "missing" }, Assert.Single(none.View.Ignored));
        var selected = SearchScopeResolution.Resolve(snapshot, null, CodeQueryParser.Parse("-context:missing").Scope);
        Assert.Equal([1L, 2L], selected.View.Included.Select(x => x.RepositoryId)); Assert.Empty(selected.Contexts);
        Assert.Equal(new IgnoredContextSelection { Name = "missing", Excluded = true }, Assert.Single(selected.View.Ignored));
        Assert.Empty(SearchScopeResolution.Resolve(Snapshot(1) with { Contexts = [context] }, new() { ContextIds = [context.ContextId] }).View.Included);
    }

    // A member's personal context wins over the workspace context of the same name, in either order.
    [Fact]
    public void Personal_context_wins_over_a_workspace_context_of_the_same_name()
    {
        var personal = new OwnedRepositoryContext { ContextId = Guid.NewGuid(), Name = "Backend", Owner = SavedContextOwner.Personal, Revision = 1,
            RepositoryIds = [1] };
        var workspace = new OwnedRepositoryContext { ContextId = Guid.NewGuid(), Name = "backend", Owner = SavedContextOwner.Workspace, Revision = 1,
            RepositoryIds = [2] };
        foreach (var contexts in new[] { new[] { personal, workspace }, [workspace, personal] })
        {
            var resolved = SearchScopeResolution.Resolve(Snapshot(2) with { Contexts = contexts }, null, CodeQueryParser.Parse("context:BACKEND").Scope);
            Assert.Equal([1L], resolved.View.Included.Select(x => x.RepositoryId));
            Assert.Equal(personal.ContextId, Assert.Single(resolved.Contexts).ContextId);
        }
        var only = SearchScopeResolution.Resolve(Snapshot(2) with { Contexts = [workspace] }, null, CodeQueryParser.Parse("context:Backend").Scope);
        Assert.Equal([2L], only.View.Included.Select(x => x.RepositoryId));
    }

    // Exclusions apply before the final 10000-repository ceiling, so an oversized catalogue can be narrowed without truncating or rejecting its intermediate union.
    [Fact]
    public void Exclusions_can_narrow_an_oversized_implicit_scope()
    {
        var snapshot = Snapshot(10001);
        var selected = SearchScopeResolution.Resolve(snapshot, new() { ExcludedRepositories = [Id(1)] });
        Assert.Equal(10000, selected.View.Included.Count); Assert.Equal(10001, selected.View.Included[^1].RepositoryId);
        Assert.Equal(1, Assert.Single(selected.View.Excluded).RepositoryId);
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => SearchScopeResolution.Resolve(snapshot, null)).Code);
    }

    // depends_on: and affected_by: keep their matches and their negations remove them; a repository either form cannot decide is left out
    // and counted by qualifier and reason only when every other selector keeps it. Undecided repositories never enter the excluded list.
    [Fact]
    public void Projection_qualifiers_narrow_by_resolved_sets_and_count_undecided_repositories()
    {
        var react = (DependencyScopeQualifier)Assert.Single(ScopeClause.Leaves(CodeQueryParser.Parse("depends_on:npm/react@^19").Scope));
        var match = new ProjectionQualifierMatch { Matched = new HashSet<long> { 1, 2 }, Undecided = new Dictionary<long, ScopeExclusionReason>
            { [4] = ScopeExclusionReason.NotAnalysed, [5] = ScopeExclusionReason.Uncertain, [6] = ScopeExclusionReason.NotAnalysed } };
        var positive = SearchScopeResolution.Resolve(Snapshot(6), new() { ExcludedRepositories = [Id(6)] }, [react], new Dictionary<CodeScopeQualifier, ProjectionQualifierMatch> { [react] = match });
        Assert.Equal([1L, 2L], positive.View.Included.Select(x => x.RepositoryId));
        Assert.Equal(6, Assert.Single(positive.View.Excluded).RepositoryId);
        Assert.Equal([(ScopeExclusionReason.NotAnalysed, 1), (ScopeExclusionReason.Uncertain, 1)],
            positive.Summary().Exclusions.Select(x => (x.Reason, x.Repositories)));
        Assert.Equal(("depends_on", "npm/react@^19"), (positive.Exclusions[0].Qualifier, positive.Exclusions[0].Value));

        var negated = react with { Excluded = true };
        var negative = SearchScopeResolution.Resolve(Snapshot(6), null, [negated], new Dictionary<CodeScopeQualifier, ProjectionQualifierMatch> { [negated] = match });
        Assert.Equal([3L], negative.View.Included.Select(x => x.RepositoryId));
        Assert.Equal([1L, 2L], negative.View.Excluded.Select(x => x.RepositoryId));
        Assert.True(negative.Exclusions.All(x => x.Negated));
        Assert.Equal(3, negative.Exclusions.Sum(x => x.Repositories));

        var advisory = (AdvisoryScopeQualifier)Assert.Single(ScopeClause.Leaves(CodeQueryParser.Parse("affected_by:CVE-2026-1234").Scope));
        var affected = new ProjectionQualifierMatch { Matched = new HashSet<long> { 2, 3 }, Undecided = new Dictionary<long, ScopeExclusionReason>
            { [1] = ScopeExclusionReason.NoAccess } };
        var both = SearchScopeResolution.Resolve(Snapshot(6), null, [react, advisory],
            new Dictionary<CodeScopeQualifier, ProjectionQualifierMatch> { [react] = match, [advisory] = affected });
        Assert.Equal([2L], both.View.Included.Select(x => x.RepositoryId));
        Assert.Equal([("affected_by", "CVE-2026-1234", ScopeExclusionReason.NoAccess, 1)],
            both.Exclusions.Where(x => x.Qualifier == "affected_by").Select(x => (x.Qualifier, x.Value, x.Reason, x.Repositories)));

        Assert.Throws<InvalidOperationException>(() => SearchScopeResolution.Resolve(Snapshot(1), null, [react]));
        Assert.Throws<InvalidOperationException>(() => SearchScopeResolution.Resolve(Snapshot(1), null, [advisory]));
    }

    // A directory narrows the selected repository set and becomes a case-sensitive literal path prefix; metacharacters cannot broaden it and sibling directories do not match.
    [Fact]
    public void Directory_scope_restricts_one_repository_and_the_content_tree()
    {
        var directory = new RepositoryDirectoryScope { RepositoryId = 2, Prefix = "src/a.b+[x]" };
        Assert.Equal([2L], SearchScopeResolution.Resolve(Snapshot(3), new() { Directory = directory }).View.Included.Select(x => x.RepositoryId));
        var original = new CodeLiteral { Text = "read" };
        var query = CodeQueryMapping.Map(original, directory);
        Assert.Equal(original.Text, query.AndNode.Children[0].Literal.Text);
        var mapped = query.AndNode.Children[1].Filter.PathRegex;
        Assert.True(Regex.IsMatch("src/a.b+[x]/file.cs", mapped, RegexOptions.None, TimeSpan.FromSeconds(1)));
        foreach (var path in new[] { "src/a.b+[x]extra/file.cs", "Src/a.b+[x]/file.cs", "src/a.b+[x]", "src/axbxx/file.cs" })
            Assert.False(Regex.IsMatch(path, mapped, RegexOptions.None, TimeSpan.FromSeconds(1)));
        Assert.NotNull(CodeQueryMapping.Map(new MatchAllCode(), directory).Filter);
        Assert.Throws<OperationFailure>(() => CodeQueryMapping.Map(new NotCode { Inner = original }, directory));
        Assert.Equal(FailureCode.PermissionDenied, Assert.Throws<OperationFailure>(() => SearchScopeResolution.Resolve(Snapshot(1), new() { Directory = directory })).Code);
    }

    // Invalid portable paths and selector/work overflow fail explicitly; directory-generated filters must still fit the engine's query string bounds.
    [Fact]
    public void Scope_and_directory_work_remain_bounded()
    {
        foreach (var prefix in new[] { "", "/src", "src/", "src//a", "../src", "src/./a", "a\nb", new string('é', 2049), "src/\ud800" })
            Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => SearchScopeResolution.Resolve(Snapshot(1),
                new() { Directory = new() { RepositoryId = 1, Prefix = prefix } })).Code);
        Assert.Equal("^snapshots/a: b\\\\c/", SearchScopeResolution.DirectoryFilter(new() { RepositoryId = 1, Prefix = "snapshots/a: b\\c" })!.Text);
        Assert.Throws<OperationFailure>(() => CodeQueryMapping.Map(new MatchAllCode(), new() { RepositoryId = 1, Prefix = new string('.', 3000) + "a" }));
        Assert.Throws<OperationFailure>(() => SearchScopeResolution.Resolve(Snapshot(1), new() { ContextIds = [Guid.Empty] }));
        var selectors = Enumerable.Range(0, 17).Select(_ => (RepositorySelector)new RepositoryGlobSelector { Pattern = "*" }).ToArray();
        Assert.Throws<OperationFailure>(() => SearchScopeResolution.Resolve(Snapshot(1), new() { Repositories = selectors, ExcludedRepositories = selectors }));
        var expensive = new RepositoryGlobSelector { Pattern = "*" + new string('a', 250) + "b" };
        var snapshot = Snapshot(1000); snapshot = snapshot with { Names = snapshot.Names.Select(x => x with { Name = new string('a', 512) }).ToArray() };
        Assert.Equal(FailureCode.ResourceExhausted, Assert.Throws<OperationFailure>(() => SearchScopeResolution.Resolve(snapshot, new() { ExcludedRepositories = [expensive] })).Code);
    }

    // Scope input and ignored output retain explicit selector variants and decimal-string repository IDs when carried through application JSON.
    [Fact]
    public void Scope_contract_round_trips_without_engine_dtos()
    {
        var scope = new SearchScope { Repositories = [Id(long.MaxValue)], ContextIds = [Guid.NewGuid()], Directory = new() { RepositoryId = long.MaxValue, Prefix = "src" } };
        var json = JsonSerializer.Serialize(scope); Assert.Contains("\"9223372036854775807\"", json);
        var restored = JsonSerializer.Deserialize<SearchScope>(json)!; Assert.Equal(scope.Repositories, restored.Repositories); Assert.Equal(scope.Directory, restored.Directory);
        IgnoredScopeEntry ignored = new IgnoredRepositorySelection { Selector = Id(long.MaxValue), Excluded = true };
        Assert.Equal(ignored, JsonSerializer.Deserialize<IgnoredScopeEntry>(JsonSerializer.Serialize(ignored)));
        IgnoredScopeEntry organization = new IgnoredOrganizationSelection { Namespace = "acme", Excluded = true };
        Assert.Contains("\"kind\":\"organization\"", JsonSerializer.Serialize(organization));
        Assert.Equal(organization, JsonSerializer.Deserialize<IgnoredScopeEntry>(JsonSerializer.Serialize(organization)));
    }

    // repo: is an unanchored, case-insensitive regex over canonical names of authorized repositories; a short name is not matched as such.
    [Theory]
    [InlineData("repo:corfedo-search", new long[] { 1 })] [InlineData("repo:corfedo/corfedo-search", new long[] { 1 })]
    [InlineData("repo:^github\\.com/corfedo/", new long[] { 1, 2 })] [InlineData("repo:CORFEDO-SEARCH$", new long[] { 1 })]
    [InlineData("repo:^corfedo/", new long[0])] [InlineData("repo:^git\\.example\\.com:8443/gitlab/team/", new long[] { 4, 5 })]
    [InlineData("repo:corfedo repo:search", new long[] { 1 })] [InlineData("repo:corfedo -repo:labs", new long[] { 1, 2 })]
    [InlineData("org:corfedo", new long[] { 1, 2 })] [InlineData("org:CORFEDO-LABS", new long[] { 3 })] [InlineData("org:team/subteam", new long[] { 5 })]
    [InlineData("org:team", new long[] { 4 })] [InlineData("-org:corfedo", new long[] { 3, 4, 5, 6 })] [InlineData("org:corfedo org:team", new long[0])]
    [InlineData("archived:only", new long[] { 2 })] [InlineData("archived:no", new long[] { 1, 3, 4, 5, 6 })] [InlineData("archived:yes", new long[] { 1, 2, 3, 4, 5, 6 })]
    [InlineData("fork:only", new long[] { 3 })] [InlineData("-fork:only", new long[] { 1, 2, 4, 5, 6 })] [InlineData("visibility:public", new long[] { 1, 2 })]
    [InlineData("visibility:private org:team", new long[] { 4 })] [InlineData("visibility:any fork:no archived:no", new long[] { 1, 4, 5, 6 })]
    [InlineData("repo:^github\\.com/CORFEDO/corfedo-search$", new long[] { 1 })] [InlineData("case:yes repo:^GITHUB\\.com/corfedo/corfedo-search$", new long[] { 1 })]
    [InlineData("repo:^github\\.com/corfedo$", new long[0])] [InlineData("-repo:^github\\.com/corfedo/legacy$", new long[] { 1, 3, 4, 5, 6 })]
    [InlineData("repo:^github\\.com/corfedo/(legacy|x)$", new long[] { 2 })] [InlineData("repo:^git\\.example\\.com:8443/gitlab/team/service$", new long[] { 4 })]
    public void Query_filters_narrow_by_canonical_name_namespace_and_metadata(string query, long[] expected)
    {
        var parsed = CodeQueryParser.Parse(query).Scope;
        Assert.Equal(expected, SearchScopeResolution.Resolve(Named(), null, parsed).View.Included.Select(x => x.RepositoryId).ToArray());
    }

    // Canonical names drop the scheme and keep the forge host with port and path prefix; a name without a namespace never matches org:.
    [Fact]
    public void Canonical_names_and_namespaces_derive_from_the_forge_origin()
    {
        var names = Named().Names;
        Assert.Equal("github.com/corfedo/corfedo-search", names[0].CanonicalName);
        Assert.Equal("git.example.com:8443/gitlab/team/subteam/service", names[4].CanonicalName);
        Assert.Equal(("corfedo", "team/subteam", ""), (names[0].Namespace, names[4].Namespace, names[5].Namespace));
    }

    // A query repo: regex that matches no authorized repository is reported as ignored with its sign.
    [Fact]
    public void Unmatched_repository_regexes_are_ignored_entries()
    {
        var selected = SearchScopeResolution.Resolve(Named(), null, CodeQueryParser.Parse("-repo:nothing repo:corfedo").Scope);
        Assert.Equal(new IgnoredRepositorySelection { Selector = new RepositoryRegexSelector { Pattern = "nothing" }, Excluded = true }, Assert.Single(selected.View.Ignored));
    }

    // An org: filter that names the owner of no authorized repository is reported as ignored with its sign; in a union the other
    // alternatives still select. Owners compare in any letter case.
    [Fact]
    public void Unmatched_owners_are_ignored_entries()
    {
        var selected = SearchScopeResolution.Resolve(Named(), null, CodeQueryParser.Parse("x (org:CORFEDO or org:corfedoo) -org:nobody -org:team").Scope);
        Assert.Equal([1L, 2L], selected.View.Included.Select(x => x.RepositoryId));
        Assert.Equal<IgnoredScopeEntry>([new IgnoredOrganizationSelection { Namespace = "corfedoo" }, new IgnoredOrganizationSelection { Namespace = "nobody", Excluded = true }],
            selected.View.Ignored);
        var none = SearchScopeResolution.Resolve(Named(), null, CodeQueryParser.Parse("x org:corfedo/corfedo-search").Scope);
        Assert.Empty(none.View.Included);
        Assert.Equal(new IgnoredOrganizationSelection { Namespace = "corfedo/corfedo-search" }, Assert.Single(none.View.Ignored));
    }

    // An anchored pattern whose metacharacters are all escaped compares names for equality; anything else, including an escaped
    // character class or an escaped final anchor, is a regex. Invalid patterns fail either way.
    [Theory]
    [InlineData("^github\\.com/corfedo/corfedo-search$", true)] [InlineData("^a\\-b\\#c\\(1\\)\\$$", true)]
    [InlineData("github\\.com/corfedo/corfedo-search", false)] [InlineData("^github\\.com/corfedo/corfedo-search", false)]
    [InlineData("^github.com/corfedo$", false)] [InlineData("^corfedo\\d$", false)] [InlineData("^corfedo\\$", false)]
    public void Anchored_escaped_literals_skip_the_regex(string pattern, bool literal)
    {
        var parsed = Assert.IsType<RepositoryScopeQualifier>(Assert.Single(ScopeClause.Leaves(CodeQueryParser.Parse("repo:" + pattern).Scope)));
        Assert.Equal(literal, parsed.Matcher!.IsLiteral);
        Assert.Equal(new RepositoryScopeQualifier { Selector = new() { Pattern = pattern } }, parsed);
        Assert.Throws<OperationFailure>(() => CodeQueryParser.Parse("repo:^a(b$"));
    }

    // Ordinal and regex case folding differ outside ASCII (Kelvin sign, final sigma), so the literal comparison applies only when the
    // literal and the name are ASCII; every other comparison gives the regex result.
    [Theory]
    [InlineData("^example\\.com/a/k$", "example.com/a/\u212A", true, true)]
    [InlineData("^example\\.com/a/\u212A$", "example.com/a/k", false, true)]
    [InlineData("^example\\.com/a/\u03C3$", "example.com/a/\u03C2", false, false)]
    [InlineData("^example\\.com/a/K$", "example.com/a/k", true, true)]
    public void Literal_matching_agrees_with_the_regex_outside_ascii(string pattern, string name, bool literal, bool matches)
    {
        var parsed = Assert.IsType<RepositoryScopeQualifier>(Assert.Single(ScopeClause.Leaves(CodeQueryParser.Parse("repo:" + pattern).Scope)));
        var remaining = 1_000L;
        Assert.Equal(literal, parsed.Matcher!.IsLiteral);
        Assert.Equal(matches, parsed.Matcher.Matches(name, ref remaining));
        Assert.Equal(matches, new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).IsMatch(name));
    }

    // A union selects what any of its alternatives selects, across filter types, and narrows like one qualifier; an alternative that
    // matches nothing is reported as ignored while the others still select.
    [Fact]
    public void Scope_unions_select_any_alternative_and_report_alternatives_that_match_nothing()
    {
        var union = SearchScopeResolution.Resolve(Named(), null, CodeQueryParser.Parse("x (repo:corfedo-search or org:team or fork:only or repo:nothing)").Scope);
        Assert.Equal([1L, 3L, 4L], union.View.Included.Select(x => x.RepositoryId));
        Assert.Equal("nothing", Assert.IsType<RepositoryRegexSelector>(Assert.IsType<IgnoredRepositorySelection>(Assert.Single(union.View.Ignored)).Selector).Pattern);
        var narrowed = SearchScopeResolution.Resolve(Named(), null, CodeQueryParser.Parse("x (repo:corfedo-search or org:team) visibility:public").Scope);
        Assert.Equal([1L], narrowed.View.Included.Select(x => x.RepositoryId));
        var excluded = SearchScopeResolution.Resolve(Named(), null, CodeQueryParser.Parse("x (org:corfedo or org:team) -repo:legacy").Scope);
        Assert.Equal([1L, 4L], excluded.View.Included.Select(x => x.RepositoryId));
        Assert.Throws<OperationFailure>(() => SearchScopeResolution.Resolve(Named(), null,
            [new ScopeClause { Alternatives = [new OrganizationScopeQualifier { Namespace = "a" }, new OrganizationScopeQualifier { Namespace = "b", Excluded = true }] }]));
    }

    // A union is true when an alternative matches, undecided when none matches and a depends_on: or affected_by: alternative cannot
    // decide, and false otherwise; an undecided repository is counted under each undecided alternative.
    [Fact]
    public void Scope_unions_with_projections_are_decided_by_any_matching_alternative()
    {
        var clauses = CodeQueryParser.Parse("x (depends_on:npm/react or repo:standalone)").Scope;
        var react = ScopeClause.Leaves(clauses).OfType<DependencyScopeQualifier>().Single();
        var match = new ProjectionQualifierMatch { Matched = new HashSet<long> { 1 }, Undecided = new Dictionary<long, ScopeExclusionReason>
            { [4] = ScopeExclusionReason.NotAnalysed, [6] = ScopeExclusionReason.Uncertain } };
        var selected = SearchScopeResolution.Resolve(Named(), null, clauses, new Dictionary<CodeScopeQualifier, ProjectionQualifierMatch> { [react] = match });
        Assert.Equal([1L, 6L], selected.View.Included.Select(x => x.RepositoryId));
        var exclusion = Assert.Single(selected.Exclusions);
        Assert.Equal(("npm/react", ScopeExclusionReason.NotAnalysed, 1, 4L), (exclusion.Value, exclusion.Reason, exclusion.Repositories, Assert.Single(exclusion.RepositoryIds)));
        Assert.Equal(("depends_on", ScopeExclusionReason.NotAnalysed, 1), Assert.Single(selected.Summary().ExclusionTotals) is var total
            ? (total.Qualifier, total.Reason, total.Repositories) : default);

        // A repository both alternatives leave undecided is listed under each, and counted once in the total of its kind and reason.
        clauses = CodeQueryParser.Parse("x (depends_on:npm/react or depends_on:npm/vue)").Scope;
        var vue = ScopeClause.Leaves(clauses).OfType<DependencyScopeQualifier>().Single(x => x.Package == "vue");
        var both = SearchScopeResolution.Resolve(Named(), null, clauses, new Dictionary<CodeScopeQualifier, ProjectionQualifierMatch>
        {
            [react] = match,
            [vue] = new() { Matched = new HashSet<long>(), Undecided = new Dictionary<long, ScopeExclusionReason> { [4] = ScopeExclusionReason.NotAnalysed } }
        });
        Assert.Equal(3, both.Exclusions.Sum(x => x.Repositories));
        Assert.Equal([("depends_on", ScopeExclusionReason.NotAnalysed, 1), ("depends_on", ScopeExclusionReason.Uncertain, 1)],
            both.ExclusionTotals.Select(x => (x.Qualifier, x.Reason, x.Repositories)));

        // Repositories a union of advisories leaves undecided are counted once per reason: one uncertain for one advisory and decided for
        // the other, one not scanned for both.
        clauses = CodeQueryParser.Parse("x (affected_by:CVE-2025-30066 or affected_by:GHSA-aaaa-bbbb-cccc)").Scope;
        var advisories = ScopeClause.Leaves(clauses).OfType<AdvisoryScopeQualifier>().ToArray();
        var scanned = SearchScopeResolution.Resolve(Named(), null, clauses, new Dictionary<CodeScopeQualifier, ProjectionQualifierMatch>
        {
            [advisories[0]] = new() { Matched = new HashSet<long>(), Undecided = new Dictionary<long, ScopeExclusionReason>
                { [4] = ScopeExclusionReason.NotAnalysed, [6] = ScopeExclusionReason.Uncertain } },
            [advisories[1]] = new() { Matched = new HashSet<long>(), Undecided = new Dictionary<long, ScopeExclusionReason> { [4] = ScopeExclusionReason.NotAnalysed } }
        });
        Assert.Equal([("affected_by", ScopeExclusionReason.NotAnalysed, 1), ("affected_by", ScopeExclusionReason.Uncertain, 1)],
            scanned.ExclusionTotals.Select(x => (x.Qualifier, x.Reason, x.Repositories)));
        Assert.Equal(3, scanned.Exclusions.Sum(x => x.Repositories));
    }

    private static RepositoryEntitlements Named()
    {
        AuthorizedRepositoryName Name(long id, string origin, string name, bool archived = false, bool fork = false,
            RepositoryVisibility visibility = RepositoryVisibility.Private) =>
            new() { RepositoryId = id, Provider = "GitHub", ForgeOrigin = origin, Name = name, IndexingEnabled = true, Archived = archived, Fork = fork, Visibility = visibility };
        const string GitLab = "https://git.example.com:8443/gitlab/";
        var names = new[]
        {
            Name(1, "https://github.com", "corfedo/corfedo-search", visibility: RepositoryVisibility.Public),
            Name(2, "https://github.com", "corfedo/legacy", archived: true, visibility: RepositoryVisibility.Public),
            Name(3, "https://github.com", "corfedo-labs/x", fork: true), Name(4, GitLab, "team/service"), Name(5, GitLab, "team/subteam/service"),
            Name(6, "https://git.example.com", "standalone")
        };
        return new() { RepositoryIds = names.Select(x => x.RepositoryId).ToArray(), Names = names };
    }
    private static RepositoryIdSelector Id(long id) => new() { RepositoryId = id };
    private static RepositoryEntitlements Snapshot(int count) => new()
    {
        RepositoryIds = Enumerable.Range(1, count).Select(x => (long)x).ToArray(),
        Names = Enumerable.Range(1, count).Select(x => new AuthorizedRepositoryName { RepositoryId = x, Name = "owner/" + x,
            Provider = "GitHub", ForgeOrigin = "https://github.com", IndexingEnabled = false }).ToArray()
    };
}
