using Corfedo.Contracts.Search;
using Corfedo.Tools.Search;
using Corfedo.Tools.Tests.Records;

namespace Corfedo.Tools.Tests.Search;

/// <summary>Search pages as tool results: items, status and match lines.</summary>
[Trait("Category", "Unit")]
public sealed class SearchToolTests
{
    private const string Revision = "0123456789abcdef0123456789abcdef01234567";
    private static readonly CodeSourceRevision Source = new() { Repository = "example.test/owner/repo", RepositoryId = 9, Revision = Revision };

    // Files keep rank order within their repository revision; items carry the repository ID, full revision and excerpt lines, the text a
    // short revision and every excerpt with its matched lines.
    [Fact]
    public void A_page_renders_every_excerpt_with_its_matches_and_returns_one_item_per_hit()
    {
        var chunk = new CodeSourceChunk { Bytes = new() { Start = 0, End = 11 }, Lines = new() { Start = 10, End = 12 }, Content = "ab\ncd\nef\n", Highlights = [new() { Start = 3, End = 5 }] };
        var second = chunk with { Lines = new() { Start = 30, End = 30 }, Content = "xy", Highlights = [new() { Start = 0, End = 1 }],
            CutBefore = true, CutAfter = true };
        var page = new CodeSearchPage
        {
            Status = CodeSearchStatus.Complete,
            Results =
            [
                new CodeFileSearchResult { Source = Source, Path = "src/a.cs", Language = "csharp", ContentMatch = new() { Chunks = [chunk, second] } },
                new CodeFileSearchResult { Source = Source, Path = "src/parse/b.cs", Language = "csharp" }
            ],
            Continuation = "next"
        };
        var output = SearchTool.Page(page);
        Assert.Equal(2, output.ResultCount);
        Assert.Equal([(ToolItemKind.Source, 9L, Revision, "src/a.cs"), (ToolItemKind.Source, 9L, Revision, "src/parse/b.cs")],
            output.Items.Select(x => (x.Kind, x.RepositoryId, x.Revision!, x.Path!)));
        Assert.Equal([new ToolLines { Start = 10, End = 12 }, new ToolLines { Start = 30, End = 30 }], output.Items[0].Lines);
        Assert.Equal("""
            status: complete
            ## example.test/owner/repo revision 0123456789ab
            src/a.cs
            10	ab
            11:	cd
            12	ef
            …
            30:	…xy…
            src/parse/b.cs
            continuation: next

            """.Replace("\r\n", "\n"), output.Render(null));
        Assert.StartsWith("status: complete\n## example.test/owner/repo revision 0123456789ab\n[c4] src/a.cs\n", output.Render(["c4", "c5"]));
        Assert.Equal("""
            {
              "status": "complete",
              "causes": [],
              "hits": [
                {
                  "ref": "r0",
                  "repository": "example.test/owner/repo",
                  "revision": "0123456789ab",
                  "path": "src/a.cs",
                  "excerpts": [
                    {
                      "startLine": 10,
                      "endLine": 12,
                      "text": "ab\ncd\nef\n",
                      "matchedLines": [
                        11
                      ]
                    },
                    {
                      "startLine": 30,
                      "endLine": 30,
                      "text": "xy",
                      "matchedLines": [
                        30
                      ]
                    }
                  ],
                  "moreMatches": false
                },
                {
                  "ref": "r1",
                  "repository": "example.test/owner/repo",
                  "revision": "0123456789ab",
                  "path": "src/parse/b.cs",
                  "excerpts": [],
                  "moreMatches": false
                }
              ],
              "continuation": "next"
            }
            """, ScriptJson.Of(output));
    }

    // A symbol page names its declarations and ends with its continuation, as a file page does.
    [Fact]
    public void A_symbol_page_ends_with_its_continuation()
    {
        var output = SearchTool.Page(new()
        {
            Status = CodeSearchStatus.Complete, ResultType = CodeResultType.Symbol, Continuation = "symbols-next",
            Results = [new CodeSymbolSearchResult { Source = Source, Status = CodeReadStatus.Found, Path = "src/a.cs", Language = "csharp",
                Symbol = new() { Id = 2, Name = "Charge", Kind = CodeSymbolKind.Method, Bytes = new() { Start = 0, End = 6 }, Lines = new() { Start = 3, End = 5 } } }]
        });
        Assert.Equal("""
            status: complete
            ## example.test/owner/repo revision 0123456789ab
            src/a.cs (method Charge)
            continuation: symbols-next

            """.Replace("\r\n", "\n"), output.Render(null));
        Assert.Contains("\"continuation\": \"symbols-next\"", ScriptJson.Of(output));
    }

    // The texts the engine did not search follow the status in quotes, with how to match them.
    [Fact]
    public void Texts_not_searched_follow_the_status()
    {
        var output = SearchTool.Page(new() { Status = CodeSearchStatus.Complete, UnsearchedTexts = ["fn", "it"] });
        Assert.Equal("""
            status: complete
            not searched (only short or common words; quote to match exactly): "fn", "it"
            no results

            """.Replace("\r\n", "\n"), output.Render(null));
        Assert.DoesNotContain("not searched", SearchTool.Page(new() { Status = CodeSearchStatus.Complete }).Render(null));
    }

    // A highlight spanning line breaks marks the lines from its first to its last byte; a highlight outside the chunk marks none.
    [Fact]
    public void Match_lines_follow_highlights_within_their_chunk()
    {
        var chunk = new CodeSourceChunk { Bytes = new() { Start = 100, End = 112 }, Lines = new() { Start = 10, End = 13 }, Content = "ab\ncd\nef\ngh",
            Highlights = [new() { Start = 1, End = 4 }, new() { Start = 9, End = 11 }, new() { Start = 20, End = 30 }] };
        Assert.Equal([10, 11, 13], SearchTool.Matched(chunk).Order());
    }

    // A repository's header names the versions behind its depends_on: matches: installed versions, or declared ranges without them.
    [Fact]
    public void Dependencies_name_the_versions_behind_depends_on_matches()
    {
        CodeSearchRepository Row(string name, params CodeSearchRepositoryDependency[] dependencies) =>
            new() { RepositoryId = name.Length, Repository = name, Host = "forge.example", Provider = "GitHub", Owner = "acme", Name = name, Dependencies = dependencies };
        var dependencies = SearchTool.Dependencies(new()
        {
            Status = CodeSearchStatus.Complete,
            RepositoryTable = [Row("forge.example/acme/a", new() { Value = "nuget/npgsql", Package = "Npgsql", Installed = ["8.0.3", "7.0.1"] },
                    new() { Value = "npm/lodash", Package = "lodash", Declared = ["^4.17.0"] }), Row("forge.example/acme/bb")]
        });
        Assert.Equal(new Dictionary<string, string> { ["forge.example/acme/a"] = "nuget/npgsql 8.0.3, 7.0.1; npm/lodash declared ^4.17.0" }, dependencies);
    }

    // Repositories are counted per failure, never named, and the engine's reasons follow; requested names and globs that matched nothing are named.
    [Fact]
    public void A_partial_status_counts_its_unavailable_repositories_and_names_the_reasons()
    {
        CodeSearchCoverage Unavailable(long id, SearchCoverageFailure failure) =>
            new() { RepositoryId = id, Repository = $"r{id}", State = SearchCoverageState.Unavailable, Failure = failure };
        var page = new CodeSearchPage
        {
            Status = CodeSearchStatus.Partial, Coverage = new() { Total = 19, Complete = 15, Unavailable = 4 },
            Repositories = [Unavailable(1, SearchCoverageFailure.NotIndexed), Unavailable(2, SearchCoverageFailure.NotIndexed), Unavailable(3, SearchCoverageFailure.Deadline)],
            Execution = new() { WorkUnits = 1, ArtifactsExamined = 1, RetainedResults = 1, PartialReasons = [SearchPartialReason.WorkLimit] }
        };
        Assert.Equal("partial (3 of 19 repositories not searched: 2 not indexed, 1 deadline; work limit)", SearchTool.Status(page));
        Assert.Equal("complete", SearchTool.Status(new() { Status = CodeSearchStatus.Complete }));
        Assert.Equal("partial (output truncated)", SearchTool.Status(new() { Status = CodeSearchStatus.Partial, OutputTruncated = true }));
        Assert.Equal("complete (no repository you can read is named acme/missing; use list_repositories to find its name; "
            + "no repository you can read matches the glob other/*; a glob matches the whole owner/name, such as acme/*)", SearchTool.Status(new()
        {
            Status = CodeSearchStatus.Complete,
            Scope = new() { Ignored = [new IgnoredRepositorySelection { Selector = new RepositoryNameSelector { Name = "acme/missing" } },
                new IgnoredRepositorySelection { Selector = new RepositoryGlobSelector { Pattern = "other/*" } }] }
        }));
        // A mistyped alternative of a union of scopes is reported although the others return results.
        Assert.Equal("complete (repo:acmee, -repo:docz matched no repository you can read; use list_repositories to find its name; "
            + "context:Backend, -context:Ops matched no saved context you can read; "
            + "org:acmee, -org:globx matched no repository you can read; org: takes the exact owner, such as acme for acme/api)", SearchTool.Status(new()
        {
            Status = CodeSearchStatus.Complete,
            Scope = new() { Ignored = [new IgnoredRepositorySelection { Selector = new RepositoryRegexSelector { Pattern = "acmee" } },
                new IgnoredRepositorySelection { Selector = new RepositoryRegexSelector { Pattern = "docz" }, Excluded = true },
                new IgnoredContextSelection { Name = "Backend" },
                new IgnoredContextSelection { Name = "Ops", Excluded = true }, new IgnoredOrganizationSelection { Namespace = "acmee" },
                new IgnoredOrganizationSelection { Namespace = "globx", Excluded = true }] }
        }));
    }

    // Each depends_on: or affected_by: value names how many repositories it left out and why, negated values with their minus; the status
    // word still describes engine coverage.
    [Fact]
    public void The_status_names_the_repositories_scope_qualifiers_left_out_by_reason()
    {
        ScopeExclusion Exclusion(string qualifier, string value, ScopeExclusionReason reason, int repositories, bool negated = false) =>
            new() { Qualifier = qualifier, Value = value, Reason = reason, Repositories = repositories, Negated = negated };
        var page = new CodeSearchPage
        {
            Status = CodeSearchStatus.Complete,
            Scope = new()
            {
                Exclusions =
                [
                    Exclusion("affected_by", "CVE-2026-0001", ScopeExclusionReason.NotAnalysed, 1, negated: true),
                    Exclusion("affected_by", "GHSA-aaaa-bbbb-cccc", ScopeExclusionReason.Uncertain, 1),
                    Exclusion("affected_by", "GHSA-aaaa-bbbb-cccc", ScopeExclusionReason.NoAccess, 2),
                    Exclusion("depends_on", "nuget/Npgsql", ScopeExclusionReason.NotAnalysed, 2),
                    Exclusion("depends_on", "nuget/Npgsql", ScopeExclusionReason.NoAccess, 1),
                    Exclusion("depends_on", "npm/lodash@^4", ScopeExclusionReason.Uncertain, 3)
                ]
            }
        };
        Assert.Equal("complete (-affected_by:CVE-2026-0001 left out 1 repository: 1 not scanned for vulnerabilities; "
            + "affected_by:GHSA-aaaa-bbbb-cccc left out 3 repositories: 2 without security access, 1 with an uncertain advisory match; "
            + "depends_on:nuget/Npgsql left out 3 repositories: 2 not analyzed for dependencies, 1 without dependency access; "
            + "depends_on:npm/lodash@^4 left out 3 repositories: 3 with a version the constraint cannot check)", SearchTool.Status(page));
    }
}
