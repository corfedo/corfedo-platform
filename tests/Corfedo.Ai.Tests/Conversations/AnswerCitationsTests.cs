using Corfedo.Ai.Conversations;

namespace Corfedo.Ai.Tests.Conversations;

/// <summary>The citation targets read from an answer's text.</summary>
[Trait("Category", "Unit")]
public sealed class AnswerCitationsTests
{
    [Fact]
    public void Links_and_citations_without_a_label_are_read_once_in_order()
    {
        const string answer = "In [the file](cite:c2), the policy ([cite:c1:1-45]) and [cite:c2]. [cite:c3](https://example.com) is a link, [cite:] is empty.";
        Assert.Equal(["c2", "c1:1-45"], AnswerCitations.Keys(answer));
    }

    // One line is the range from it to itself.
    [Fact]
    public void A_target_is_a_key_with_an_optional_line_or_lines()
    {
        Assert.Equal((12, null, null), AnswerCitations.Parse("c12"));
        Assert.Equal((12, 40, 58), AnswerCitations.Parse("c12:40-58"));
        Assert.Equal((12, 48, 48), AnswerCitations.Parse("c12:48"));
        foreach (var malformed in new[] { "c0", "12", "c12:58-40", "c12:0", "c12:0-3", "c12:3-", "c12:1-2:x", "c12:" }) Assert.Null(AnswerCitations.Parse(malformed));
    }
}
