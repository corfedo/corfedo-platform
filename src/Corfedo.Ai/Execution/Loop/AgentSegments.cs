using System.Xml.Linq;
using Corfedo.Ai.Prompts;
using Corfedo.Ai.Context;
using Corfedo.Data.Entities.Ai;
using Microsoft.Extensions.AI;

namespace Corfedo.Ai.Execution.Loop;

/// <summary>
/// Context segments. When the next request of an instance would exceed its threshold, the instance continues in a new segment whose request
/// is the frozen tools and system prompt and one user message: the run context the instance started with, if any, then the instance's
/// task, its work log bounded to a quarter of the threshold, and its latest turn as data (assistant text and tool results, truncated to at
/// most another quarter of the threshold, measured as escaped XML text). The message holds no tool call and result pairs and no reasoning.
/// When the tools, system prompt, run context, task and work log alone exceed the threshold, the context is exhausted.
/// </summary>
internal static class AgentSegments
{
    public const string ContextExhausted = "context_exhausted";

    private const double BytesPerToken = 3.5;

    private const string Note = "Your context was condensed to stay within the model's limits. The work log lists what you did; earlier tool results are not repeated, so call the tools again to re-read anything you need. Citation keys of this run stay valid. Continue the task.";

    /// <summary>The user message that starts a new segment, or null when the context is exhausted.</summary>
    public static string? Render(string systemPrompt, IReadOnlyList<AITool> tools, IReadOnlyList<AgentTranscriptEntry> transcript, long threshold)
    {
        var quarter = (int)(threshold / 4 * BytesPerToken);
        var context = transcript.OfType<TranscriptRuntimeNote>().LastOrDefault(x => x.Text.StartsWith(RunContextNote.Element, StringComparison.Ordinal))?.Text;
        var segment = new XElement("context_segment", new XElement("note", Note), new XElement("task", Task(transcript)),
            new XElement("work_log", WorkLog.Render(transcript, quarter)));
        var used = Estimate(systemPrompt, tools, context, segment);
        if (used > threshold) return null;

        var turn = LatestTurn(transcript);
        if (turn.Count == 0) return Message(context, segment);
        var sizes = turn.Select(x => Utf8Text.Size(x.Text, escaped: true)).ToArray();
        // Element names and attributes of the turn are a little more than its text; a smaller room is tried until the message fits.
        for (var room = (int)(Math.Min(threshold - used, threshold / 4) * BytesPerToken); ; room /= 2)
        {
            var shares = Shares(sizes, room);
            var latest = new XElement(segment);
            latest.Add(new XElement("latest_turn", turn.Select((item, index) =>
            {
                var text = Utf8Text.Prefix(item.Text, shares[index], escaped: true);
                return new XElement(item.Name, item.Tool is null ? null : new XAttribute("tool", item.Tool),
                    text.Length < item.Text.Length ? new XAttribute("truncated", "true") : null, text);
            })));
            if (Estimate(systemPrompt, tools, context, latest) <= threshold || room == 0) return Message(context, latest);
        }
    }

    private static string Message(string? context, XElement segment) => (context is null ? "" : context + "\n") + PromptXml.Write(segment);

    private static long Estimate(string systemPrompt, IReadOnlyList<AITool> tools, string? context, XElement segment) =>
        AgentRequests.EstimateTokens([new(ChatRole.System, systemPrompt), new(ChatRole.User, Message(context, segment))], tools);

    // The instance's own task: its last user input that is not the opening message of a segment. A forked subagent's transcript starts with
    // its parent's entries, so its task follows them.
    private static string Task(IReadOnlyList<AgentTranscriptEntry> transcript)
    {
        for (var index = transcript.Count - 1; index >= 0; index--)
            if (transcript[index] is TranscriptUserInput input && (index == 0 || transcript[index - 1] is not TranscriptSegmentStarted)) return input.Text;
        return "";
    }

    private sealed record TurnItem
    {
        public required string Name { get; init; }
        public string? Tool { get; init; }
        public required string Text { get; init; }
    }

    // The assistant text and the tool results of the last step, results in the order of their calls.
    private static List<TurnItem> LatestTurn(IReadOnlyList<AgentTranscriptEntry> transcript)
    {
        var steps = transcript.Where(x => x.StepNumber > 0 && x is TranscriptAssistantText or TranscriptToolCall or TranscriptToolResult).Select(x => x.StepNumber)
            .ToArray();
        if (steps.Length == 0) return [];
        var last = steps.Max();
        var entries = transcript.Where(x => x.StepNumber == last).ToArray();
        var calls = entries.OfType<TranscriptToolCall>().ToArray();
        var results = entries.OfType<TranscriptToolResult>().GroupBy(x => x.ToolInvocationId).ToDictionary(x => x.Key, x => x.Last());
        List<TurnItem> items = [.. entries.OfType<TranscriptAssistantText>().Where(x => x.Text.Length > 0)
            .Select(x => new TurnItem { Name = "assistant_text", Text = x.Text })];
        items.AddRange(calls.Where(x => results.ContainsKey(x.ToolInvocationId))
            .Select(x => new TurnItem { Name = "tool_result", Tool = x.ToolName, Text = results[x.ToolInvocationId].Content }));
        return items;
    }

    // Splits the room among the items: each gets an equal share of what is left, and an item smaller than its share returns the rest.
    private static int[] Shares(int[] sizes, int room)
    {
        var shares = new int[sizes.Length];
        var remaining = Math.Max(room, 0);
        var order = Enumerable.Range(0, sizes.Length).OrderBy(x => sizes[x]).ThenBy(x => x).ToArray();
        for (var position = 0; position < order.Length; position++)
        {
            var share = remaining / (order.Length - position);
            shares[order[position]] = Math.Min(sizes[order[position]], share);
            remaining -= shares[order[position]];
        }
        return shares;
    }
}
