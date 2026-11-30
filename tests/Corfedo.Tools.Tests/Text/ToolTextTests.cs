using Corfedo.Tools.Text;

namespace Corfedo.Tools.Tests.Text;

/// <summary>The plain-text form of search, read, directory and repository results.</summary>
[Trait("Category", "Unit")]
public sealed class ToolTextTests
{
    [Fact]
    public void Search_hits_are_grouped_by_repository_and_revision_with_numbered_lines_and_marked_matches()
    {
        var text = ToolText.Search(
        [
            new() { Cite = "c1", Repository = "forge.example/acme/a", Revision = "abc", Title = "src/a.cs",
                Excerpts = [new() { Start = 3, Text = "one\ntwo\n", Matched = new HashSet<int> { 4 } }, new() { Start = 9, Text = "nine is cu", CutAfter = true }],
                Truncated = true },
            new() { Cite = "c2", Repository = "forge.example/acme/b", Revision = "def", Title = "src/b.cs (class B)", Excerpts = [new() { Start = 1, Text = "class B\n" }] },
            new() { Cite = "c3", Repository = "forge.example/acme/a", Revision = "abc", Title = "src/c.cs" },
            new() { Cite = "c4", Repository = "forge.example/acme/c" },
        ], "partial (output truncated)", continuation: "next");
        Assert.Equal("""
            status: partial (output truncated)
            ## forge.example/acme/a revision abc
            [c1] src/a.cs
            3	one
            4:	two
            …
            9	nine is cu…
            … more matches in this file
            [c3] src/c.cs
            ## forge.example/acme/b revision def
            [c2] src/b.cs (class B)
            1	class B
            ## forge.example/acme/c
            [c4] repository
            continuation: next

            """.Replace("\r\n", "\n"), text);
    }

    // A cut line has an ellipsis where it is cut. Excerpts that continue on the next line have no ellipsis line between them, and an
    // excerpt that ends at the file end without a line break is not cut.
    [Fact]
    public void Cut_lines_are_marked_and_adjacent_excerpts_follow_directly()
    {
        var text = ToolText.Search([new()
        {
            Repository = "r", Title = "src/a.cs",
            Excerpts =
            [
                new() { Start = 8, Text = "{\n    var run = (_, _) => ", CutAfter = true }, new() { Start = 10, Text = "}\n" },
                new() { Start = 15, Text = "ublic Task Run() => run(", CutBefore = true, CutAfter = true }, new() { Start = 20, Text = "last" }
            ]
        }], "complete", null);
        Assert.Equal("""
            status: complete
            ## r
            src/a.cs
            8	{
            9	    var run = (_, _) => …
            10	}
            …
            15	…ublic Task Run() => run(…
            …
            20	last

            """.Replace("\r\n", "\n"), text);
    }

    // MCP and the API text form carry no citation keys.
    [Fact]
    public void Without_keys_items_start_with_their_title()
    {
        Assert.Equal("status: complete\n## r revision abc\nsrc/a.cs\n1:\tx\n",
            ToolText.Search([new() { Repository = "r", Revision = "abc", Title = "src/a.cs", Excerpts = [new() { Start = 1, Text = "x\n", Matched = new HashSet<int> { 1 } }] }],
                "complete", null));
        Assert.Equal("## r\nsrc/ (0 entries)\n", ToolText.Tree(null, "r", null, "src", [], null, null));
    }

    // Control characters from repositories are escaped; a tab keeps its meaning and a line break separates lines.
    [Fact]
    public void Control_characters_are_escaped()
    {
        Assert.Equal("## r\na\\u001b[31m.cs (2 lines)\n1\tred\\u001b[0m\tx\n2\ty\\u0007\n",
            ToolText.Read(new() { Repository = "r", Path = "a\u001b[31m.cs", LineCount = 2, Content = "red\u001b[0m\tx\r\ny\a\n" }));
    }

    // A repository's header names the versions behind its depends_on: matches.
    [Fact]
    public void Search_headers_carry_the_details_given_per_repository() =>
        Assert.Equal("""
            status: complete
            ## forge.example/acme/a (nuget/npgsql 8.0.3, 7.0.1; npm/lodash declared ^4.17.0)
            [c1] repository
            ## forge.example/acme/bb
            [c2] repository

            """.Replace("\r\n", "\n"), ToolText.Search([new() { Cite = "c1", Repository = "forge.example/acme/a" }, new() { Cite = "c2", Repository = "forge.example/acme/bb" }],
            "complete", null, new Dictionary<string, string> { ["forge.example/acme/a"] = "nuget/npgsql 8.0.3, 7.0.1; npm/lodash declared ^4.17.0" }));

    [Fact]
    public void Repositories_are_listed_one_per_line_with_their_ref_selector_revision_and_commit_date()
    {
        Assert.Equal("120 repositories, 51-53 on this page\nforge.example/acme/a HEAD revision abc committed 2026-10-20T12:32:05Z\n"
            + "forge.example/acme/b refs/tags/v1 revision def\nforge.example/acme/c not indexed\ncontinuation: next\n",
            ToolText.Repositories([new() { Name = "forge.example/acme/a", Ref = "HEAD", Revision = "abc",
                CommittedAt = new DateTimeOffset(2026, 10, 20, 14, 32, 5, TimeSpan.FromHours(2)) }, new() { Name = "forge.example/acme/b", Ref = "refs/tags/v1", Revision = "def" },
                new() { Name = "forge.example/acme/c", Ref = null, Revision = null }], 120, 50, "next"));
        Assert.Equal("1 repository\nforge.example/acme/a not indexed\n", ToolText.Repositories([new() { Name = "forge.example/acme/a" }], 1, 0, null));
        Assert.Equal("4 repositories, none on this page\n", ToolText.Repositories([], 4, 4, null));
        Assert.Equal("no repositories\n", ToolText.Repositories([], 0, 0, null));
    }

    // A cut read names the line to continue at; a file that is not UTF-8 text has no lines.
    [Fact]
    public void A_read_names_its_lines_numbers_them_from_its_start_and_where_it_continues()
    {
        Assert.Equal("""
            ## forge.example/acme/a revision abc
            [c1] src/a.cs (csharp, lines 40-41 of 90)
            40	a
            41	b

            """.Replace("\r\n", "\n"), ToolText.Read(new()
        {
            Cite = "c1", Repository = "forge.example/acme/a", Revision = "abc", Path = "src/a.cs", Language = "csharp", Start = 40, End = 41, LineCount = 90, Content = "a\nb\n"
        }));
        Assert.Equal("## r\n[c2] x (lines 1-2 of 3, truncated)\n1\ta\n2\tb…\ncontinue with start_line 3\n",
            ToolText.Read(new() { Cite = "c2", Repository = "r", Path = "x", Start = 1, End = 2, LineCount = 3, Truncated = true, NextLine = 3, Content = "a\nb" }));
        Assert.Equal("## r\nx.bin (4 lines, not UTF-8 text)\n", ToolText.Read(new() { Repository = "r", Path = "x.bin", LineCount = 4, Content = null }));
    }

    // The page's entry count heads the entries, named within their directory; a directory ends with a slash and a file shows its size.
    [Fact]
    public void A_tree_counts_its_page_and_lists_names_within_its_directory_with_a_slash_for_directories_and_sizes_for_files()
    {
        Assert.Equal("""
            ## forge.example/acme/a revision abc
            [c7] src/app/ (4 entries on this page, more follow)
            module/
            README.md	1000 B
            code.cs	17 KiB
            data.bin	3 MiB
            continuation: next

            """.Replace("\r\n", "\n"), ToolText.Tree("c7", "forge.example/acme/a", "abc", "src/app",
            [
                new() { Path = "src/app/module", Directory = true }, new() { Path = "src/app/README.md", Directory = false, Size = 1000 },
                new() { Path = "src/app/code.cs", Directory = false, Size = 17360 }, new() { Path = "src/app/data.bin", Directory = false, Size = 3 * 1024 * 1024 }
            ], null, "next"));
        Assert.Equal("## r\n[c1] / (1 entry)\nsrc/\n", ToolText.Tree("c1", "r", null, "", [new() { Path = "src", Directory = true }], null, null));
        Assert.Equal("status: partial (work limit)\n## r\n[c1] / (0 entries)\n", ToolText.Tree("c1", "r", null, "", [], "partial (work limit)", null));
    }
}
