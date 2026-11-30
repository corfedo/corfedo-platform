using System.Text.Json;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Features.Repositories.Names;
using Corfedo.Features.Search.Scope;

namespace Corfedo.Features.Tests.Search.Scope;

[Trait("Category", "Unit")]
public sealed class RepositoryScopeTests
{
    private static AuthorizedRepositoryName Repository(long id, string name = "owner/project", string provider = "GitHub", string origin = "https://github.com",
        bool gone = false) =>
        new() { RepositoryId = id, Name = name, Provider = provider, ForgeOrigin = origin, IndexingEnabled = false, Gone = gone };

    // Omitted scope includes all captured authorized repositories, including unindexed ones; explicit empty scope always denies.
    [Fact]
    public void Omitted_and_empty_scope_have_distinct_meanings()
    {
        var repositories = new[] { Repository(2), Repository(1) };
        Assert.Equal([1L, 2L], RepositoryScopeResolution.Resolve(repositories, null));
        Assert.Equal(FailureCode.PermissionDenied, Assert.Throws<OperationFailure>(() => RepositoryScopeResolution.Resolve(repositories, [])).Code);
        Assert.Equal(FailureCode.PermissionDenied, Assert.Throws<OperationFailure>(() => RepositoryScopeResolution.Resolve([], null)).Code);
    }

    // Selectors intersect the already-authorized set; duplicate selectors do not duplicate IDs and absent/inaccessible IDs have the same error.
    [Fact]
    public void Explicit_ids_are_intersected_without_exposing_other_membership()
    {
        var repositories = new[] { Repository(2), Repository(1) };
        Assert.Equal([2L], RepositoryScopeResolution.Resolve(repositories,
            [new RepositoryIdSelector { RepositoryId = 2 }, new RepositoryIdSelector { RepositoryId = 2 }, new RepositoryIdSelector { RepositoryId = 3 }]));
        var unknown = Assert.Throws<OperationFailure>(() => RepositoryScopeResolution.Resolve(repositories, [new RepositoryIdSelector { RepositoryId = 3 }]));
        var hidden = Assert.Throws<OperationFailure>(() => RepositoryScopeResolution.Resolve(repositories, [new RepositoryIdSelector { RepositoryId = 4 }]));
        Assert.Equal(unknown.Code, hidden.Code); Assert.Equal(unknown.Message, hidden.Message);
    }

    // Exact names are case-insensitive but forge-qualified, so identical names on another provider/origin cannot become a guessed identity.
    [Fact]
    public void Names_preserve_provider_and_origin_qualification()
    {
        var repositories = new[] { Repository(1), Repository(2, provider: "GitLab", origin: "https://git.example"), Repository(3, origin: "https://enterprise.example") };
        Assert.Equal([2L], RepositoryScopeResolution.Resolve(repositories,
            [new RepositoryNameSelector { Provider = "GitLab", ForgeOrigin = "https://git.example", Name = "OWNER/PROJECT" }]));
        Assert.Equal([3L], RepositoryScopeResolution.Resolve(repositories,
            [new RepositoryGlobSelector { Provider = "GitHub", ForgeOrigin = "https://enterprise.example", Pattern = "*/PROJECT" }]));
        Assert.Equal([1L, 2L, 3L], RepositoryScopeResolution.Resolve(repositories, [new RepositoryGlobSelector { Pattern = "owner/*" }]));
    }

    // An unqualified name selects a canonical name or the current name of exactly one authorized repository, case-insensitively; an
    // ambiguous current name never selects one of its matches and lists the authorized canonical candidates.
    [Fact]
    public void Unqualified_names_select_canonical_or_unique_current_names()
    {
        var repositories = new[] { Repository(1), Repository(2, provider: "GitLab", origin: "https://git.example"), Repository(3, "owner/another") };
        var ambiguous = Assert.Throws<OperationFailure>(() => RepositoryScopeResolution.Resolve(repositories, [new RepositoryNameSelector { Name = "OWNER/PROJECT" }]));
        Assert.Equal(FailureCode.AmbiguousRepository, ambiguous.Code); Assert.Equal(["git.example/owner/project", "github.com/owner/project"], ambiguous.Candidates);
        Assert.Equal([2L], RepositoryScopeResolution.Resolve(repositories, [new RepositoryNameSelector { Name = "GIT.EXAMPLE/owner/project" }]));
        Assert.Equal([3L], RepositoryScopeResolution.Resolve(repositories, [new RepositoryNameSelector { Name = "OWNER/ANOTHER" }]));
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => RepositoryScopeResolution.Resolve(repositories,
            [new RepositoryNameSelector { Name = "owner/project", Provider = "GitHub" }])).Code);
    }

    // A repository recreated on its forge repeats its canonical name: neither match is guessed, the name is listed once and only IDs tell
    // them apart. A repository gone from its forge leaves names, globs and the omitted scope, so its successor resolves by name again.
    [Fact]
    public void Repeated_canonical_names_are_ambiguous_and_gone_repositories_leave_names()
    {
        var repositories = new[] { Repository(1), Repository(2), Repository(3, "owner/other") };
        var ambiguous = Assert.Throws<OperationFailure>(() => RepositoryScopeResolution.Resolve(repositories, [new RepositoryNameSelector { Name = "github.com/owner/project" }]));
        Assert.Equal(FailureCode.AmbiguousRepository, ambiguous.Code); Assert.Equal(["github.com/owner/project"], ambiguous.Candidates);
        Assert.Contains("repository ID", ambiguous.Message);
        var work = RepositoryScopeResolution.MaximumMatchWork;
        var found = RepositoryNameMatch.Find(repositories, "owner/project", ref work);
        Assert.True(found.Ambiguous); Assert.Equal([1L, 2L], found.Matches.Select(x => x.RepositoryId));

        repositories = [Repository(1, gone: true), Repository(2), Repository(3, "owner/other", gone: true)];
        Assert.Equal([2L], RepositoryScopeResolution.Resolve(repositories, [new RepositoryNameSelector { Name = "github.com/owner/project" }]));
        Assert.Equal([2L], RepositoryScopeResolution.Resolve(repositories, [new RepositoryGlobSelector { Pattern = "owner/*" }]));
        Assert.Equal([2L], RepositoryScopeResolution.Resolve(repositories, null));
        Assert.Equal([1L, 3L], RepositoryScopeResolution.Resolve(repositories,
            [new RepositoryIdSelector { RepositoryId = 1 }, new RepositoryIdSelector { RepositoryId = 3 }]));
        Assert.Equal(FailureCode.RepositoryNotFound, Assert.Throws<OperationFailure>(() =>
            RepositoryNameMatch.Single(repositories, "owner/other", ref work)).Code);
    }

    // Globs cover the whole name, treat slash like other characters, escape metacharacters literally, and never interpret regex syntax.
    [Theory]
    [InlineData("a/*", "a/b/c", true)] [InlineData("a?b", "a/b", true)]
    [InlineData("*", "", true)] [InlineData("ab", "xaby", false)]
    [InlineData("a\\*b", "a*b", true)] [InlineData("a\\?b", "a?b", true)]
    [InlineData("a\\\\b", "a\\b", true)] [InlineData("[a].(b)+", "[a].(b)+", true)]
    [InlineData("[a]", "a", false)] [InlineData("a*b*c", "axybzc", true)]
    [InlineData("*aaab", "aaaaaaaaab", true)] [InlineData("*aaab", "aaaaaaaaac", false)]
    [InlineData("CAFÉ/*", "café/repo", true)] [InlineData("?x", "😀x", true)]
    [InlineData("𐐀*", "𐐨/repo", true)]
    public void Glob_contract_is_bounded_and_literal(string pattern, string name, bool matches)
    {
        var selectors = new RepositorySelector[] { new RepositoryGlobSelector { Pattern = pattern } };
        if (matches) Assert.Equal([1L], RepositoryScopeResolution.Resolve([Repository(1, name)], selectors));
        else Assert.Equal(FailureCode.PermissionDenied, Assert.Throws<OperationFailure>(() => RepositoryScopeResolution.Resolve([Repository(1, name)], selectors)).Code);
    }

    // A catalogue may exceed 10000 entries: an implicit oversized result fails, while narrowing it remains possible without dropping allowed rows.
    [Fact]
    public void Large_catalogue_is_not_truncated_into_a_complete_scope()
    {
        var repositories = Enumerable.Range(1, 10001).Select(id => Repository(id, "owner/repo" + id)).ToArray();
        Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => RepositoryScopeResolution.Resolve(repositories, null)).Code);
        Assert.Equal([10001L], RepositoryScopeResolution.Resolve(repositories, [new RepositoryNameSelector
            { Provider = "GitHub", ForgeOrigin = "https://github.com", Name = "owner/repo10001" }]));
        Assert.Equal(10000, RepositoryScopeResolution.Resolve(repositories.Take(10000).ToArray(), null).Count);
    }

    // Invalid/oversized selectors fail before matching; a deliberate worst-case wildcard also exhausts the aggregate work cap explicitly.
    [Fact]
    public void Selection_limits_refuse_excess_work_instead_of_returning_a_partial_set()
    {
        RepositorySelector[][] invalid = [
            [new RepositoryIdSelector { RepositoryId = 0 }],
            [new RepositoryGlobSelector { Pattern = "a\\" }], [new RepositoryGlobSelector { Pattern = "a\\b" }],
            [new RepositoryGlobSelector { Pattern = new string('a', 257) }],
            [new RepositoryGlobSelector { Pattern = "*", Provider = "GitHub" }],
            [new RepositoryNameSelector { Provider = "", ForgeOrigin = "", Name = "owner/project" }],
            // Providers are named as ForgeProvider members; "Bitbucket" is BitbucketCloud.
            [new RepositoryNameSelector { Provider = "Bitbucket", ForgeOrigin = "https://bitbucket.org", Name = "owner/project" }],
            Enumerable.Range(0, 33).Select(_ => (RepositorySelector)new RepositoryGlobSelector { Pattern = "*" }).ToArray()
        ];
        foreach (var selectors in invalid) Assert.Equal(FailureCode.InvalidArgument, Assert.Throws<OperationFailure>(() => RepositoryScopeResolution.Resolve([Repository(1)], selectors)).Code);
        var repositories = Enumerable.Range(1, 1000).Select(id => Repository(id, new string('a', 512))).ToArray();
        var expensive = new RepositoryGlobSelector { Pattern = "*" + new string('a', 250) + "b" };
        Assert.Equal(FailureCode.ResourceExhausted, Assert.Throws<OperationFailure>(() => RepositoryScopeResolution.Resolve(repositories, [expensive])).Code);
    }

    // Application JSON preserves the explicit selector variant and decimal-string 64-bit identity; returned ID snapshots cannot be mutated.
    [Fact]
    public void Scope_contract_round_trips_without_exposing_mutable_result_storage()
    {
        RepositorySelector selector = new RepositoryIdSelector { RepositoryId = long.MaxValue };
        var json = JsonSerializer.Serialize(selector); Assert.Contains("\"9223372036854775807\"", json);
        Assert.Equal(selector, JsonSerializer.Deserialize<RepositorySelector>(json));
        var result = RepositoryScopeResolution.Resolve([Repository(1)], null);
        Assert.Throws<NotSupportedException>(() => ((IList<long>)result)[0] = 2);
    }
}
