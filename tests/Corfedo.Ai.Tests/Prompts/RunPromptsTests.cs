using Corfedo.Ai.Prompts;

namespace Corfedo.Ai.Tests.Prompts;

/// <summary>A stored prompt is keyed by its text, sections and omissions together.</summary>
[Trait("Category", "Unit")]
public sealed class RunPromptsTests
{
    private static ComposedPrompt Prompt(string reason, string templateHash = "aa") => new()
    {
        SystemPrompt = "<identity>\nYou answer.\n</identity>",
        Sections = [new() { Id = "identity", TemplateHash = templateHash, ContentHash = "bb" }],
        Omissions = [new() { Id = "delegation", Reason = reason }]
    };

    // Identical compositions share a row; the same text with other omission reasons or template hashes gets its own.
    [Fact]
    public void The_hash_covers_the_text_sections_and_omissions()
    {
        Assert.Equal(RunPrompts.Hash(Prompt("delegate unavailable")), RunPrompts.Hash(Prompt("delegate unavailable")));
        Assert.NotEqual(RunPrompts.Hash(Prompt("delegate unavailable")), RunPrompts.Hash(Prompt("no depth")));
        Assert.NotEqual(RunPrompts.Hash(Prompt("delegate unavailable")), RunPrompts.Hash(Prompt("delegate unavailable", templateHash: "cc")));
        Assert.Equal(32, RunPrompts.Hash(Prompt("delegate unavailable")).Length);
    }
}
