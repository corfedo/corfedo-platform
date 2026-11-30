using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Context;

/// <summary>
/// A deterministic digest of an agent's own steps, without step 0, the context it started with: its text between tool calls, and each tool
/// call with its arguments and a one-line digest of its result (result count, citation keys with repository, path and lines, truncation,
/// continuation and error flags), never the returned content. The digest is read from the result exactly as the model received it. A bounded log keeps its newest entries; the
/// oldest collapse into one line with their count.
/// </summary>
internal static partial class WorkLog
{
    // Characters of agent text, call arguments, subagent answers and result digests one entry keeps, and items one digest lists.
    private const int MaximumEntryText = 1000, MaximumListedItems = 10;

    public static string Render(IReadOnlyList<AgentTranscriptEntry> transcript, int maximumBytes)
    {
        var results = transcript.OfType<TranscriptToolResult>().GroupBy(x => x.ToolInvocationId).ToDictionary(x => x.Key, x => x.Last());
        List<string> entries = [];
        foreach (var entry in transcript.Where(x => x.StepNumber > 0))
            switch (entry)
            {
                case TranscriptAssistantText { Text.Length: > 0 } text:
                    entries.Add(Line(text.StepNumber, "wrote: " + Shorten(text.Text.Trim())));
                    break;
                case TranscriptToolCall call:
                    entries.Add(Line(call.StepNumber, $"{call.ToolName} {Shorten(call.Arguments)} → "
                        + (results.TryGetValue(call.ToolInvocationId, out var result) ? Shorten(Digest(result)) : "no result")));
                    break;
            }
        return Bound(entries, maximumBytes);
    }

    /// <summary>
    /// The newest entries within <paramref name="maximumBytes"/> of UTF-8 as escaped XML text, which is how requests carry the log, after one
    /// line counting the collapsed older entries.
    /// </summary>
    private static string Bound(List<string> entries, int maximumBytes)
    {
        var sizes = entries.Select(x => Utf8Text.Size(x, escaped: true) + 1).ToArray();
        var size = sizes.Sum();
        var collapsed = 0;
        while (collapsed < entries.Count && size + (collapsed == 0 ? 0 : Encoding.UTF8.GetByteCount(Collapsed(collapsed)) + 1) > maximumBytes)
            size -= sizes[collapsed++];
        var log = new StringBuilder();
        if (collapsed > 0) log.Append(Collapsed(collapsed)).Append('\n');
        foreach (var entry in entries.Skip(collapsed)) log.Append(entry).Append('\n');
        return log.ToString();
    }

    private static string Collapsed(int count) => $"[{count.ToString(CultureInfo.InvariantCulture)} earlier entries omitted]";

    private static string Line(int step, string text) => $"[step {step.ToString(CultureInfo.InvariantCulture)}] {text}";

    private static string Digest(TranscriptToolResult result)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(result.Content); }
        catch (JsonException) { return result.IsError ? Size(result) + ", error" : TextDigest(result); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Size(result) + (result.IsError ? ", error" : "");
            if (result.IsError)
                return "error " + (root.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String ? code.GetString() : "unknown");
            if (root.TryGetProperty("answer", out var answer) && answer.ValueKind == JsonValueKind.String)
                return $"answer ({Text(root, "outcome") ?? "completed"}): {Shorten(answer.GetString()!)}";
            List<string> items = [];
            Cited(root, items);
            var count = root.TryGetProperty("results", out var hits) && hits.ValueKind == JsonValueKind.Array ? hits.GetArrayLength()
                : root.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array ? entries.GetArrayLength()
                : root.TryGetProperty("repositories", out var repositories) && repositories.ValueKind == JsonValueKind.Array ? repositories.GetArrayLength() : items.Count;
            if (count == 0 && items.Count == 0) return Size(result);
            var digest = new StringBuilder(count == 1 ? "1 result" : $"{count.ToString(CultureInfo.InvariantCulture)} results");
            if (items.Count > 0) digest.Append(": ").AppendJoin("; ", items.Take(MaximumListedItems));
            if (items.Count > MaximumListedItems) digest.Append($"; and {(items.Count - MaximumListedItems).ToString(CultureInfo.InvariantCulture)} more");
            if (Flag(root, "truncated") || Flag(root, "output_truncated")) digest.Append(", truncated");
            if (Text(root, "continuation") is not null) digest.Append(", more available");
            return digest.ToString();
        }
    }

    // A text result (ToolText): the items, which start with their citation key in brackets, each with the repository of its section, or the listed repositories.
    private static string TextDigest(TranscriptToolResult result)
    {
        List<string> items = [];
        string? repository = null;
        foreach (var line in result.Content.Split('\n'))
            if (line.StartsWith("## ", StringComparison.Ordinal)) repository = line[3..].Split(' ')[0];
            else if (line.StartsWith("[c", StringComparison.Ordinal) && line.IndexOf("] ", StringComparison.Ordinal) is > 2 and var close)
                items.Add($"{line[1..close]} {repository} {line[(close + 2)..]}");
        // A repository listing has no citation keys: its first line counts the repositories, then each has a line.
        var lines = result.Content.Split('\n');
        if (items.Count == 0 && RepositoryCount().IsMatch(lines[0]))
            items.AddRange(lines.Skip(1).Where(x => x.Length > 0 && !x.StartsWith("continuation: ", StringComparison.Ordinal)).Select(x => x.Split(' ')[0]));
        if (items.Count == 0) return Size(result);
        var digest = new StringBuilder(items.Count == 1 ? "1 result" : $"{items.Count.ToString(CultureInfo.InvariantCulture)} results");
        digest.Append(": ").AppendJoin("; ", items.Take(MaximumListedItems));
        if (items.Count > MaximumListedItems) digest.Append($"; and {(items.Count - MaximumListedItems).ToString(CultureInfo.InvariantCulture)} more");
        if (result.Content.Contains("\ncontinuation: ", StringComparison.Ordinal)) digest.Append(", more available");
        return digest.ToString();
    }

    // Each returned item with a citation key: the key, the repository name and, when present, the path and lines.
    private static void Cited(JsonElement element, List<string> items)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) Cited(item, items);
            return;
        }
        if (element.ValueKind != JsonValueKind.Object) return;
        if (Text(element, "cite") is { } key)
        {
            var item = new StringBuilder(key);
            if (Text(element, "repository") is { } repository) item.Append(' ').Append(repository);
            if ((Text(element, "path") ?? Text(element, "directory")) is { } path) item.Append(' ').Append(path);
            if (Lines(element) is { } lines) item.Append(':').Append(lines);
            items.Add(item.ToString());
            return;
        }
        foreach (var property in element.EnumerateObject()) Cited(property.Value, items);
    }

    // The item's line range, or the range its excerpts span.
    private static string? Lines(JsonElement item)
    {
        if (Number(item, "start_line") is { } start) return Number(item, "end_line") is { } end && end != start ? $"{start}-{end}" : $"{start}";
        if (!item.TryGetProperty("excerpts", out var excerpts) || excerpts.ValueKind != JsonValueKind.Array || excerpts.GetArrayLength() == 0) return null;
        var ranges = excerpts.EnumerateArray().Select(x => (Start: Number(x, "start_line"), End: Number(x, "end_line"))).Where(x => x.Start is not null).ToArray();
        return ranges.Length == 0 ? null : $"{ranges.Min(x => x.Start)}-{ranges.Max(x => x.End ?? x.Start)}";
    }

    private static long? Number(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Flag(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string Size(TranscriptToolResult result) => $"{Encoding.UTF8.GetByteCount(result.Content).ToString(CultureInfo.InvariantCulture)} bytes";

    private static string Shorten(string text)
    {
        var line = text.ReplaceLineEndings(" ");
        if (line.Length <= MaximumEntryText) return line;
        var end = MaximumEntryText;
        if (char.IsHighSurrogate(line[end - 1])) end--;
        return line[..end] + "…";
    }

    [GeneratedRegex("^(no|[0-9]+) repositor(y|ies)(,|$)")]
    private static partial Regex RepositoryCount();
}
