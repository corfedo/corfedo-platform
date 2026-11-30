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
}
