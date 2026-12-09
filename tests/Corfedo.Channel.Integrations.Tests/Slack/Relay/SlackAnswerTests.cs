using System.Text;
using System.Text.Json.Nodes;
using Corfedo.Channel.Integrations.Deliveries.Answer;
using Corfedo.Contracts.Ai;

namespace Corfedo.Channel.Integrations.Tests.Slack.Relay;

/// <summary>Answer Markdown for Slack: the link rules, what a streaming answer settles on, the split into messages and the cited sources.</summary>
public sealed class SlackAnswerTests
{
    private const int Limit = 200;
    private static string Note(ReplacedBlock block) => $"[file {block.FileName}]";
    private static int Length(string text) => text.Length;

    [Theory]
    [InlineData("See [docs](https://example.com/a).", "See [docs](https://example.com/a).")]
    [InlineData("The [retry loop](cite:c7:40-58) runs.", "The retry loop runs.")]
    [InlineData("A [diagram](artifact:9a1e) and [notes](docs/notes.md).", "A diagram and notes.")]
    [InlineData("Open [the log](file:///var/log/app.log).", "Open the log.")]
    [InlineData("It retries [cite:c3], then fails [cite:c3:1-2].", "It retries, then fails.")]
    [InlineData("![chart](https://example.com/c.png) ![flow](artifact:1)", "[chart](https://example.com/c.png) flow")]
    [InlineData("Log at <file:///var/log/app.log> or <https://example.com>.", "Log at /var/log/app.log or <https://example.com>.")]
    [InlineData("Code `[x](cite:c1)` stays.", "Code `[x](cite:c1)` stays.")]
    [InlineData("A [label with `code`](cite:c1).", "A label with `code`.")]
    [InlineData("\\[not a link](cite:c1)", "\\[not a link](cite:c1)")]
    public void Links_keep_only_web_destinations(string answer, string expected) => Assert.Equal(expected, AnswerMarkdown.Links(answer));

    [Fact]
    public void Links_leave_fenced_code_and_drop_definitions_of_other_destinations()
    {
        const string answer = "Text [a][r].\n\n```md\n[x](cite:c1)\n```\n[r]: file:///etc/passwd\n[w]: https://example.com";
        Assert.Equal("Text [a][r].\n\n```md\n[x](cite:c1)\n```\n[w]: https://example.com", AnswerMarkdown.Links(answer));
    }

    [Theory]
    [InlineData("Done.\nSee [the loop](cite:c", "Done.\nSee")]
    [InlineData("Run `git sta", "Run")]
    [InlineData("A [label]", "A")]
    [InlineData("A [label] and more", "A [label] and more")]
    [InlineData("Line\n``", "Line\n")]
    [InlineData("Line\n[r]: file", "Line\n")]
    [InlineData("```cs\nvar x = [", "```cs\nvar x = [")]
    [InlineData("Ends with \\", "Ends with")]
    [InlineData("Plain text", "Plain text")]
    [InlineData("It retries ", "It retries")]
    public void A_streaming_answer_settles_before_constructs_still_open(string text, string settled) =>
        Assert.Equal(settled, text[..AnswerMarkdown.Settled(text)]);

    [Theory]
    [InlineData("Intro [the loop](cite:c1:4-9) and `code [x](cite:c2)` with ![img](artifact:1) and [web](https://e.com/(a)).\n\nNext <file:///tmp/x> end.")]
    [InlineData("It retries [cite:c3]. It fails [cite:c4]\nand [cite:c5], *then [a [nested] label](cite:c6)* stops.")]
    [InlineData("A [label over\ntwo lines](cite:c1) and a < b > c <mailto:x@y.z>.\r\n```cs\nvar x = [1](cite:c2);\n```\nDone [cite:c1]")]
    public void Settled_text_only_grows_as_the_answer_streams(string answer)
    {
        var previous = "";
        for (var length = 0; length <= answer.Length; length++)
        {
            var text = answer[..length];
            var settled = AnswerMarkdown.Links(text[..AnswerMarkdown.Settled(text)]);
            Assert.StartsWith(previous, settled, StringComparison.Ordinal);
            previous = settled;
        }
        Assert.Equal(AnswerMarkdown.Links(answer), previous);
    }

    [Fact]
    public void Citations_are_listed_once_in_order_outside_code()
    {
        const string answer = "A [x](cite:c2:10-20), [cite:c1] and [y](cite:c2:10-20) `[z](cite:c5)`.\n```\n[w](cite:c6)\n```\n[v](cite:c9) [bad](cite:x1)";
        Assert.Equal(["c2:10-20", "c1", "c9"], AnswerMarkdown.Citations(answer));
        Assert.Equal(("c2", 10, 20), AnswerSources.Target("c2:10-20"));
        Assert.Equal(("c1", (int?)null, (int?)null), AnswerSources.Target("c1"));
    }

    [Fact]
    public void An_answer_that_fits_is_one_message()
    {
        var message = Assert.Single(AnswerSplit.Split("# Title\n\nShort answer.", Limit, Length, Note));
        Assert.Equal(("# Title\n\nShort answer.", 0), (message.Markdown, message.Replaced.Count));
    }

    [Fact]
    public void Heading_sections_start_new_messages()
    {
        var (first, second) = ("## One\n\n" + Words(110), "## Two\n\n" + Words(110));
        var messages = AnswerSplit.Split(first + "\n\n" + second, Limit, Length, Note);
        Assert.Equal([first, second], messages.Select(x => x.Markdown));
    }

    [Fact]
    public void A_long_section_splits_between_its_blocks()
    {
        var paragraphs = Enumerable.Range(1, 4).Select(i => $"Paragraph {i} " + Words(70)).ToArray();
        var messages = AnswerSplit.Split("## Only\n\n" + string.Join("\n\n", paragraphs), Limit, Length, Note);
        Assert.True(messages.Count > 1);
        Assert.All(messages, x => Assert.True(x.Markdown.Length <= Limit));
        Assert.Equal("## Only\n\n" + string.Join("\n\n", paragraphs), string.Join("\n\n", messages.Select(x => x.Markdown)));
    }

    [Fact]
    public void A_long_code_fence_splits_at_lines_and_reopens_with_its_language()
    {
        var lines = Enumerable.Range(1, 30).Select(i => $"var line{i:D2} = {i};").ToArray();
        var messages = AnswerSplit.Split("```csharp\n" + string.Join("\n", lines) + "\n```", Limit, Length, Note);
        Assert.True(messages.Count > 1);
        Assert.All(messages, x =>
        {
            Assert.True(x.Markdown.Length <= Limit);
            Assert.StartsWith("```csharp\n", x.Markdown, StringComparison.Ordinal);
            Assert.EndsWith("\n```", x.Markdown, StringComparison.Ordinal);
        });
        Assert.Equal(lines, messages.SelectMany(x => x.Markdown.Split('\n')[1..^1]));
    }

    [Fact]
    public void A_long_table_splits_at_rows_and_repeats_its_header_and_alignment()
    {
        var rows = Enumerable.Range(1, 20).Select(i => $"| row {i:D2} | value {i:D2} |").ToArray();
        var messages = AnswerSplit.Split("| Name | Value |\n| :--- | ---: |\n" + string.Join("\n", rows), Limit, Length, Note);
        Assert.True(messages.Count > 1);
        Assert.All(messages, x => Assert.StartsWith("| Name | Value |\n| :--- | ---: |\n", x.Markdown, StringComparison.Ordinal));
        Assert.Equal(rows, messages.SelectMany(x => x.Markdown.Split('\n')[2..]));
    }

    [Fact]
    public void A_long_list_splits_between_items()
    {
        var items = Enumerable.Range(1, 12).Select(i => $"- Item {i:D2} with [a link](https://example.com/{i})\n  and a continuation line").ToArray();
        var messages = AnswerSplit.Split(string.Join("\n", items), Limit, Length, Note);
        Assert.True(messages.Count > 1);
        Assert.All(messages, x =>
        {
            Assert.True(x.Markdown.Length <= Limit);
            Assert.StartsWith("- Item", x.Markdown, StringComparison.Ordinal);
        });
        Assert.Equal(string.Join("\n", items), string.Join("\n", messages.Select(x => x.Markdown)));
    }

    [Fact]
    public void A_block_that_cannot_be_split_is_a_file_with_a_note_in_its_place()
    {
        var line = "x" + new string('y', Limit);
        var fence = "```py\nprint('" + new string('z', Limit) + "')\n```";
        var messages = AnswerSplit.Split("Before.\n\n" + line + "\n\n" + fence + "\n\nAfter.", Limit, Length, Note);

        var text = string.Join("\n\n", messages.Select(x => x.Markdown));
        Assert.Equal("Before.\n\n[file answer-part-1.md]\n\n[file answer-part-2.py]\n\nAfter.", text);
        var files = messages.SelectMany(x => x.Replaced).ToList();
        Assert.Equal([(1, "answer-part-1.md", line), (2, "answer-part-2.py", "print('" + new string('z', Limit) + "')")],
            files.Select(x => (x.Number, x.FileName, x.Content)));
        // Each file follows the message holding its note.
        Assert.All(messages, x => Assert.All(x.Replaced, f => Assert.Contains($"[file {f.FileName}]", x.Markdown, StringComparison.Ordinal)));
    }

    [Fact]
    public void A_long_fence_or_table_without_rows_is_a_file()
    {
        var fence = "```" + new string('a', Limit) + "\n```";
        var table = "| " + new string('h', Limit) + " |\n| --- |";
        var messages = AnswerSplit.Split(fence + "\n\n" + table, Limit, Length, Note);

        Assert.Equal("[file answer-part-1.txt]\n\n[file answer-part-2.md]", string.Join("\n\n", messages.Select(x => x.Markdown)));
        Assert.Equal([fence, table], messages.SelectMany(x => x.Replaced).Select(x => x.Content));
    }

    [Fact]
    public void Sources_list_cited_evidence_in_order_with_web_links()
    {
        var conversation = Guid.NewGuid();
        AiConversationEvidence[] evidence =
        [
            new() { Key = "c1", Kind = AiContextReferenceKind.Source, RepositoryId = 7, RepositoryName = "github.com/acme/api", Revision = "abc1234", Path = "src/Retry.cs" },
            new() { Key = "c2", Kind = AiContextReferenceKind.Directory, RepositoryId = 7, RepositoryName = "github.com/acme/api", Revision = "abc1234", Path = "src/net" },
            new() { Key = "c3", Kind = AiContextReferenceKind.Repository, RepositoryId = 8 }
        ];
        const string answer = "See [x](cite:c1:10-20), [y](cite:c2), [z](cite:c1:30-30), [one](cite:c1:44), [cite:c3] and [gone](cite:c9).";

        var sources = AnswerSources.Build(AnswerMarkdown.Citations(answer), evidence, new Uri("https://acme.corfedo.test/"), conversation);

        var thread = $"https://acme.corfedo.test/threads/{conversation:D}";
        Assert.Equal([(1, "Retry.cs:10–20, 30, 44", "github.com/acme/api", "src/Retry.cs", "Lines 10–20, 30, 44"), (2, "net", "github.com/acme/api", "src/net", null),
            (3, AnswerSources.WithoutAccess, AnswerSources.WithoutAccess, null, null)],
            sources.Select(x => (x.Index, x.Text, x.Repository, x.Path, x.Lines)));
        Assert.Equal(thread, sources[2].Url);
        var file = Token(sources[0].Url, thread, "source");
        Assert.Equal(("7", "src/Retry.cs", "abc1234", 10, 20), (file["r"]!.GetValue<string>(), file["p"]!.GetValue<string>(), file["c"]!.GetValue<string>(),
            file["l"]![0]!.GetValue<int>(), file["l"]![1]!.GetValue<int>()));
        var directory = Token(sources[1].Url, thread, "directory");
        Assert.Equal(("7", "src/net", "abc1234"), (directory["r"]!.GetValue<string>(), directory["p"]!.GetValue<string>(), directory["c"]!.GetValue<string>()));
    }

    // A cited repository root, a directory with an empty path, opens the root's listing under the repository's name.
    [Fact]
    public void A_repository_root_opens_its_directory_listing()
    {
        var conversation = Guid.NewGuid();
        AiConversationEvidence[] evidence =
            [new() { Key = "c1", Kind = AiContextReferenceKind.Directory, RepositoryId = 7, RepositoryName = "github.com/acme/api", Revision = "abc1234", Path = "" }];

        var source = Assert.Single(AnswerSources.Build(AnswerMarkdown.Citations("See [root](cite:c1)."), evidence, new Uri("https://acme.corfedo.test/"), conversation));

        Assert.Equal(("github.com/acme/api", "github.com/acme/api", (string?)null), (source.Text, source.Repository, source.Path));
        var directory = Token(source.Url, $"https://acme.corfedo.test/threads/{conversation:D}", "directory");
        Assert.Equal(("7", "", "abc1234"), (directory["r"]!.GetValue<string>(), directory["p"]!.GetValue<string>(), directory["c"]!.GetValue<string>()));
    }

    // A finding and an advisory link to their security pages; an advisory belongs to no repository.
    [Fact]
    public void Findings_and_advisories_link_to_their_security_pages()
    {
        AiConversationEvidence[] evidence =
        [
            new() { Key = "c1", Kind = AiContextReferenceKind.Finding, RepositoryId = 7, RepositoryName = "github.com/acme/api", FindingId = 193 },
            new() { Key = "c2", Kind = AiContextReferenceKind.Advisory, AdvisoryId = "GHSA-aaaa-bbbb-cccc" }
        ];

        var sources = AnswerSources.Build(AnswerMarkdown.Citations("See [f](cite:c1) and [a](cite:c2)."), evidence, new Uri("https://acme.corfedo.test/"), Guid.NewGuid());

        Assert.Equal([(1, "Finding 193", "github.com/acme/api", "https://acme.corfedo.test/security/findings/7/193"),
            (2, "GHSA-aaaa-bbbb-cccc", AnswerSources.Advisory, "https://acme.corfedo.test/security/advisories/GHSA-aaaa-bbbb-cccc")],
            sources.Select(x => (x.Index, x.Text, x.Repository, x.Url)));
    }

    private static JsonObject Token(string url, string thread, string kind)
    {
        Assert.StartsWith(thread + "?preview=" + kind + ".", url, StringComparison.Ordinal);
        var encoded = url[(thread.Length + "?preview=".Length + kind.Length + 1)..].Replace('-', '+').Replace('_', '/');
        return JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(encoded.PadRight(encoded.Length + (4 - encoded.Length % 4) % 4, '='))))!.AsObject();
    }

    private static string Words(int length) => string.Concat(Enumerable.Repeat("word ", length / 5 + 1))[..length].TrimEnd();
}
