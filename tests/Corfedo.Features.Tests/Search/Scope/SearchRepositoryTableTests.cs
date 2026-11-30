using Corfedo.Contracts.Search;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Scope;
using Corfedo.Features.Search.State;

namespace Corfedo.Features.Tests.Search.Scope;

[Trait("Category", "Unit")]
public sealed class SearchRepositoryTableTests
{
    private const string GitLab = "https://git.example.com:8443/gitlab/";

    // The table names the repositories of results, coverage and exclusions, and those an exact negated selector removed, with
    // the host (port and path prefix included), owner (nested groups included) and name of each; other scoped repositories are absent.
    [Fact]
    public void Table_names_every_repository_the_page_mentions_with_its_name_parts()
    {
        var qualifiers = CodeQueryParser.Parse(@"-repo:^github\.com/corfedo/legacy$ depends_on:npm/react@^19").Scope;
        var react = ScopeClause.Leaves(qualifiers).OfType<DependencyScopeQualifier>().Single();
        var selection = SearchScopeResolution.Resolve(Catalogue(), null, qualifiers, new Dictionary<CodeScopeQualifier, ProjectionQualifierMatch>
        {
            [react] = new() { Matched = new HashSet<long> { 1, 2, 4, 6, 7 }, Undecided = new Dictionary<long, ScopeExclusionReason> { [3] = ScopeExclusionReason.NotAnalysed } }
        });
        Assert.Equal([1L, 4L, 6L, 7L], selection.View.Included.Select(x => x.RepositoryId));
        var page = new CodeSearchPage
        {
            Status = CodeSearchStatus.Complete, Scope = selection.Summary(),
            Results = [new CodeFileSearchResult { Source = new() { RepositoryId = 1, Repository = "github.com/corfedo/corfedo-search", Revision = new string('a', 40) }, Path = "src/lib.rs", Language = "rust" },
                new CodeRepositorySearchResult { RepositoryId = 4, Repository = "git.example.com:8443/gitlab/team/subteam/service" }],
            Repositories = [new() { RepositoryId = 6, Repository = "git.example.com/standalone", State = SearchCoverageState.Unavailable }]
        };
        Assert.Equal([3L], Assert.Single(page.Scope.Exclusions).RepositoryIds);

        Assert.Equal(
        [
            Row(6, "git.example.com/standalone", "git.example.com", "", "standalone"),
            Row(4, "git.example.com:8443/gitlab/team/subteam/service", "git.example.com:8443/gitlab", "team/subteam", "service"),
            Row(1, "github.com/corfedo/corfedo-search", "github.com", "corfedo", "corfedo-search"),
            Row(2, "github.com/corfedo/legacy", "github.com", "corfedo", "legacy"),
            Row(3, "github.com/corfedo/x", "github.com", "corfedo", "x")
        ], SearchRepositoryTable.Build(selection, page));
    }

    // Rows carry the versions behind each positive depends_on: value a repository matched, keyed by the value as written; only named
    // repositories have rows, and a negated qualifier adds none.
    [Fact]
    public void Rows_of_named_repositories_carry_the_versions_behind_their_depends_on_matches()
    {
        var qualifiers = CodeQueryParser.Parse("depends_on:nuget/npgsql depends_on:npm/react@^19 -depends_on:npm/vue").Scope;
        var (npgsql, react) = (ScopeClause.Leaves(qualifiers).OfType<DependencyScopeQualifier>().ElementAt(0), ScopeClause.Leaves(qualifiers).OfType<DependencyScopeQualifier>().ElementAt(1));
        var vue = ScopeClause.Leaves(qualifiers).OfType<DependencyScopeQualifier>().ElementAt(2);
        var selection = SearchScopeResolution.Resolve(Catalogue(), null, qualifiers, new Dictionary<CodeScopeQualifier, ProjectionQualifierMatch>
        {
            [npgsql] = new() { Matched = new HashSet<long> { 1, 7 }, Undecided = new Dictionary<long, ScopeExclusionReason>(), Versions = new Dictionary<long, DependencyMatchVersions>
            {
                [1] = new() { Package = "Npgsql", Installed = ["8.0.3", "7.0.1"] }, [7] = new() { Package = "Npgsql", Declared = ["8.*"] }
            } },
            [react] = new() { Matched = new HashSet<long> { 1, 7 }, Undecided = new Dictionary<long, ScopeExclusionReason>(), Versions = new Dictionary<long, DependencyMatchVersions>
            {
                [1] = new() { Package = "react", Installed = ["19.1.0"] }, [7] = new() { Package = "react", Installed = ["19.0.0"] }
            } },
            [vue] = new() { Matched = new HashSet<long>(), Undecided = new Dictionary<long, ScopeExclusionReason>() }
        });
        Assert.Equal([1L, 7L], selection.View.Included.Select(x => x.RepositoryId));
        var row = Assert.Single(SearchRepositoryTable.Build(selection, [1L]));
        Assert.Equal([("nuget/npgsql", "Npgsql", "8.0.3,7.0.1", ""), ("npm/react@^19", "react", "19.1.0", "")],
            row.Dependencies.Select(x => (x.Value, x.Package, string.Join(',', x.Installed), string.Join(',', x.Declared))));
        Assert.Equal(["nuget/npgsql declared 8.*", "npm/react@^19 19.0.0"], SearchRepositoryTable.Build(selection, [7L]).Single().Dependencies
            .Select(x => x.Value + (x.Installed.Count > 0 ? " " + string.Join(',', x.Installed) : " declared " + string.Join(',', x.Declared))));
    }

    // An exclusion counts every undecided repository but names only the first 20 in catalogue order, so the table stays bounded.
    [Fact]
    public void Exclusions_name_at_most_twenty_repositories()
    {
        var catalogue = new RepositoryEntitlements
        {
            RepositoryIds = Enumerable.Range(1, 25).Select(x => (long)x).ToArray(),
            Names = Enumerable.Range(1, 25).Select(x => Name(x, "https://github.com", $"owner/r{x:00}")).ToArray()
        };
        var react = (DependencyScopeQualifier)Assert.Single(ScopeClause.Leaves(CodeQueryParser.Parse("depends_on:npm/react@^19").Scope));
        var selection = SearchScopeResolution.Resolve(catalogue, null, [react], new Dictionary<CodeScopeQualifier, ProjectionQualifierMatch>
        {
            [react] = new() { Matched = new HashSet<long>(), Undecided = Enumerable.Range(1, 25).ToDictionary(x => (long)x, _ => ScopeExclusionReason.NotAnalysed) }
        });
        var exclusion = Assert.Single(selection.Summary().Exclusions);
        Assert.Equal(25, exclusion.Repositories);
        Assert.Equal(Enumerable.Range(1, ScopeExclusion.MaximumNamed).Select(x => (long)x), exclusion.RepositoryIds);
        var table = SearchRepositoryTable.Build(selection, new CodeSearchPage { Status = CodeSearchStatus.Complete, Scope = selection.Summary() });
        Assert.Equal(exclusion.RepositoryIds, table.Select(x => x.RepositoryId));
    }

    // A scope that selects nothing names nothing, and a page without a resolved selection has an empty table.
    [Fact]
    public void Empty_scope_has_an_empty_table()
    {
        var selection = SearchScopeResolution.Resolve(Catalogue(), new() { Repositories = [] });
        Assert.Empty(selection.View.Included);
        Assert.Empty(SearchRepositoryTable.Build(selection, []));
        Assert.Empty(SearchRepositoryTable.Build(null, [1L]));
    }

    // Confirmation re-reads the names of mentioned repositories from the current entitlements and drops those the actor lost.
    [Fact]
    public void Confirmation_drops_mentioned_repositories_the_actor_can_no_longer_read()
    {
        var react = (DependencyScopeQualifier)Assert.Single(ScopeClause.Leaves(CodeQueryParser.Parse("depends_on:npm/react@^19").Scope));
        var selection = SearchScopeResolution.Resolve(Catalogue(), null, [react], new Dictionary<CodeScopeQualifier, ProjectionQualifierMatch>
        {
            [react] = new() { Matched = new HashSet<long> { 1 }, Undecided = new Dictionary<long, ScopeExclusionReason> { [2] = ScopeExclusionReason.NotAnalysed, [3] = ScopeExclusionReason.Uncertain } }
        });
        Assert.Equal([2L, 3L], selection.Mentioned.Select(x => x.RepositoryId));
        var current = Catalogue();
        current = current with { RepositoryIds = current.RepositoryIds.Where(x => x != 3).ToArray(), Names = current.Names.Where(x => x.RepositoryId != 3).ToArray() };
        var confirmed = SearchScopeResolution.Confirm(selection, current, [1]);
        Assert.Equal([2L], confirmed.Mentioned.Select(x => x.RepositoryId));
        Assert.Equal([1L, 2L], SearchRepositoryTable.Build(confirmed, [1L, 3L]).Select(x => x.RepositoryId));
    }

    private static CodeSearchRepository Row(long id, string repository, string host, string owner, string name) =>
        new() { RepositoryId = id, Repository = repository, Host = host, Provider = "GitHub", Owner = owner, Name = name };
    private static AuthorizedRepositoryName Name(long id, string origin, string name) =>
        new() { RepositoryId = id, Provider = "GitHub", ForgeOrigin = origin, Name = name, IndexingEnabled = true };
    private static RepositoryEntitlements Catalogue()
    {
        var names = new[]
        {
            Name(1, "https://github.com", "corfedo/corfedo-search"), Name(2, "https://github.com", "corfedo/legacy"), Name(3, "https://github.com", "corfedo/x"),
            Name(4, GitLab, "team/subteam/service"), Name(6, "https://git.example.com", "standalone"), Name(7, "https://github.com", "other/y")
        };
        return new() { RepositoryIds = names.Select(x => x.RepositoryId).ToArray(), Names = names };
    }
}
