using Corfedo.Ai.Execution.Loop;
using Corfedo.Data.Entities.Ai;
using Microsoft.Extensions.AI;

namespace Corfedo.Ai.Tests.Execution.Loop;

/// <summary>The opening message of a context segment and its size.</summary>
[Trait("Category", "Unit")]
public sealed class AgentSegmentRenderingTests
{
    // Markup-heavy results grow when escaped; the message still fits, and it starts with the run context the instance started with.
    [Fact]
    public void A_segment_with_markup_heavy_results_fits_its_threshold_and_keeps_the_run_context()
    {
        var call = Guid.NewGuid();
        AgentTranscriptEntry[] transcript =
        [
            new TranscriptRuntimeNote { Text = "<run_context>\n<current_time>2026-10-20T00:00:00Z</current_time>\n</run_context>" },
            new TranscriptUserInput { Text = "Where is the index built?" },
            new TranscriptAssistantText { StepNumber = 1, Text = "Reading <markup> & more." },
            new TranscriptToolCall { StepNumber = 1, ToolInvocationId = call, ToolName = "read_file", Arguments = """{"path":"a.html"}""" },
            new TranscriptToolResult { StepNumber = 1, ToolInvocationId = call, Content = string.Concat(Enumerable.Repeat("<a>&</a>", 6_000)) },
        ];
        const long threshold = 4_000;
        var segment = AgentSegments.Render("You are Corfedo.", [], transcript, threshold)!;

        Assert.StartsWith("<run_context>\n<current_time>2026-10-20T00:00:00Z</current_time>\n</run_context>\n<context_segment>", segment);
        Assert.Contains("""<tool_result tool="read_file" truncated="true">&lt;a&gt;&amp;&lt;/a&gt;""", segment);
        Assert.InRange(AgentRequests.EstimateTokens([new(ChatRole.System, "You are Corfedo."), new(ChatRole.User, segment)], []), 1_000, threshold);
        Assert.Equal(segment, AgentSegments.Render("You are Corfedo.", [], transcript, threshold));
    }
}
