using Corfedo.Channel.Mcp.Ai;
using Corfedo.Contracts.Ai;

namespace Corfedo.Channel.Mcp.Tests.Ai;

[Trait("Category", "Unit")]
public sealed class AnswerTextTests
{
    // Citation links become locations a read tool accepts; unknown keys keep their label or stay as written.
    [Fact]
    public void Citations_render_as_locations()
    {
        AiConversationEvidence[] citations =
        [
            new() { Key = "c1", Kind = AiContextReferenceKind.Source, RepositoryId = 7, RepositoryName = "github.com/corfedo/search", Path = "src/lib.rs" },
            new() { Key = "c2", Kind = AiContextReferenceKind.Directory, RepositoryId = 7, RepositoryName = "github.com/corfedo/search", Path = "src/" },
            new() { Key = "c3", Kind = AiContextReferenceKind.Advisory, AdvisoryId = "GHSA-1234" },
            new() { Key = "c4", Kind = AiContextReferenceKind.Source, RepositoryId = 9, Path = "a.cs" }
        ];
        Assert.Equal("In the selector (corfedo/search/src/lib.rs:10-20), corfedo/search/src/, advisory GHSA-1234, repository 9/a.cs, missing and [cite:c9].",
            AnswerText.Render(
                "In [the selector](cite:c1:10-20), [cite:c2], [cite:c3], [cite:c4], [missing](cite:c9) and [cite:c9].", citations));
        Assert.Equal("The default (corfedo/search/src/lib.rs:48) and corfedo/search/src/lib.rs:7.",
            AnswerText.Render("[The default](cite:c1:48) and [cite:c1:7-7].", citations));
    }
}
