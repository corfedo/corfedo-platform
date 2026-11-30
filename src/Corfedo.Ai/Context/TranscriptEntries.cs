using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Context;

internal static class TranscriptEntries
{
    /// <summary>A copy of the entry's content, without its instance, ordinal and step.</summary>
    public static AgentTranscriptEntry Copy(AgentTranscriptEntry entry) => entry switch
    {
        TranscriptUserInput x => new TranscriptUserInput { Text = x.Text },
        TranscriptAssistantText x => new TranscriptAssistantText { Text = x.Text },
        TranscriptToolCall x => new TranscriptToolCall { ToolInvocationId = x.ToolInvocationId, ToolName = x.ToolName, Arguments = x.Arguments },
        TranscriptToolResult x => new TranscriptToolResult { ToolInvocationId = x.ToolInvocationId, Content = x.Content, IsError = x.IsError },
        TranscriptReasoning x => new TranscriptReasoning { Provider = x.Provider, Endpoint = x.Endpoint, Model = x.Model, Continuation = x.Continuation },
        TranscriptRuntimeNote x => new TranscriptRuntimeNote { Text = x.Text },
        TranscriptSegmentStarted => new TranscriptSegmentStarted(),
        _ => throw new InvalidOperationException($"Unknown transcript entry {entry.GetType().Name}.")
    };
}
