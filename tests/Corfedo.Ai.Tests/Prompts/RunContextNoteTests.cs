using Corfedo.Data.Entities.Ai;
using Corfedo.Ai.Prompts;

namespace Corfedo.Ai.Tests.Prompts;

[Trait("Category", "Unit")]
public sealed class RunContextNoteTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Names_and_labels_are_escaped_and_elements_are_one_per_line()
    {
        var reference = new MessageContextReference
        {
            Kind = ContextReferenceKind.Source, RepositoryId = 7, Revision = "abc", Path = "src/\"a\".cs", StartLine = 3, EndLine = 9, Label = "<b> & c"
        };
        var note = RunContextNote.Render(Now, Now.AddMinutes(-5), [(7, "forge.example/team/<main>")], [reference],
            new Dictionary<long, string> { [7] = "forge.example/team/<main>" });
        Assert.Equal("""
            <run_context>
            <current_time>2026-10-19T12:00:00Z</current_time>
            <since_previous_message>5 minutes</since_previous_message>
            <sources>
            <note>The user limited the sources to these repositories. list_repositories lists all of them.</note>
            <repository>forge.example/team/&lt;main&gt;</repository>
            </sources>
            <context_references>
            <reference kind="source" repository="forge.example/team/&lt;main&gt;" revision="abc" path="src/&quot;a&quot;.cs" lines="3-9">&lt;b&gt; &amp; c</reference>
            </context_references>
            </run_context>
            """.ReplaceLineEndings("\n"), note);
    }

    [Fact]
    public void Each_kind_renders_its_identity_and_quoted_text_or_query_as_content()
    {
        MessageContextReference[] references =
        [
            new() { Kind = ContextReferenceKind.Quote, Text = "Retries <three> times", RunId = Guid.NewGuid(), Label = "Retries" },
            new() { Kind = ContextReferenceKind.DiagramNode, Title = "Indexing", MessageId = Guid.NewGuid(), Label = "Claim" },
            new() { Kind = ContextReferenceKind.Search, Text = "repo:main retry", CaseSensitive = true, Label = "retry" },
            new() { Kind = ContextReferenceKind.Finding, RepositoryId = 7, FindingId = 9, Label = "GHSA-1 · lodash" },
            new() { Kind = ContextReferenceKind.Advisory, AdvisoryId = "GHSA-1", Label = "GHSA-1" },
            new() { Kind = ContextReferenceKind.Package, Ecosystem = Corfedo.Data.Entities.Intelligence.DependencyEcosystem.Npm, PackageName = "lodash",
                Version = "4.17.21", Label = "lodash 4.17.21" },
        ];
        var note = RunContextNote.Render(Now, null, null, references, new Dictionary<long, string> { [7] = "forge.example/acme/web" });
        Assert.Contains("""
            <context_references>
            <reference kind="quote" from="your earlier answer">Retries &lt;three&gt; times</reference>
            <reference kind="diagram_node" diagram="Indexing" from="an earlier user message">Claim</reference>
            <reference kind="search" case_sensitive="true">repo:main retry</reference>
            <reference kind="finding" repository="forge.example/acme/web" finding_id="9">GHSA-1 · lodash</reference>
            <reference kind="advisory" id="GHSA-1">GHSA-1</reference>
            <reference kind="package" ecosystem="npm" name="lodash" version="4.17.21">lodash 4.17.21</reference>
            </context_references>
            """.ReplaceLineEndings("\n"), note);
    }

    [Fact]
    public void Long_gaps_warn_of_reindexing_and_long_selections_are_cut_with_a_count()
    {
        var repositories = Enumerable.Range(1, RunContextNote.MaximumListedRepositories + 3).Select(id => ((long)id, $"r{id}")).ToArray();
        var note = RunContextNote.Render(Now, Now.AddDays(-2), repositories, [], new Dictionary<long, string>());
        Assert.Contains("2 days; repositories may have been reindexed", note);
        Assert.Equal(20, RunContextNote.MaximumListedRepositories);
        Assert.Equal(RunContextNote.MaximumListedRepositories, note.Split("<repository>").Length - 1);
        Assert.Contains("<repository>r20</repository>", note);
        Assert.DoesNotContain("<repository>r21</repository>", note);
        Assert.Contains("<more_repositories count=\"3\" />", note);
        Assert.Contains("<sources>all repositories you can read</sources>", RunContextNote.Render(Now, null, null, [], new Dictionary<long, string>()));
    }
}
