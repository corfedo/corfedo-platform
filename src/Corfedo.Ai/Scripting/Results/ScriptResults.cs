using System.Globalization;
using System.Text;
using Corfedo.Ai.Runs.Tools;
using Corfedo.Ai.Scripting.Calls;
using Corfedo.Ai.Scripting.Engine;
using Corfedo.Tools;

namespace Corfedo.Ai.Scripting.Results;

/// <summary>
/// What the model receives from a script: its return value (a string as is, anything else as JSON) cut at the result limit, its console
/// output and a line summarizing its calls by tool with their total time and failures by code. A failed script returns the failure with its
/// console output and call summary instead. The refs in the content are taken out of it: the items they name are the evidence the call
/// records, and each ref's offset in the content is where its citation key goes.
/// </summary>
internal static class ScriptResults
{
    public static ScriptContent Render(ScriptRun run, ScriptCalls calls, int resultBytes)
    {
        var summary = Summary(calls);
        if (run.Failure is { } failure)
            return new()
            {
                Content = ToolResults.Failure(failure.Code, failure.Message, failure.Retryable, console: run.Console.Empty ? null : run.Console.Text, calls: summary),
                Items = [], Citations = []
            };
        var text = new StringBuilder();
        if (run.Value is null) text.Append("The script returned no value.\n");
        else
        {
            var value = Cut(run.Value, resultBytes, calls);
            text.Append(value);
            if (value.Length < run.Value.Length) text.Append($"\n[the result was cut at {resultBytes >> 10} KiB; return less]");
            text.Append('\n');
        }
        if (!run.Console.Empty) text.Append("console:\n").Append(run.Console.Text);
        text.Append(summary).Append('\n');
        return Refs(text.ToString(), calls);
    }

    // "calls: search_code 412 in 3.2 s (unavailable 2), read_file 20 in 0.4 s", or "calls: none".
    private static string Summary(ScriptCalls calls)
    {
        var tools = calls.Statistics();
        if (tools.Count == 0) return "calls: none";
        return "calls: " + string.Join(", ", tools.Select(x =>
        {
            var line = $"{x.Tool} {x.Statistics.Calls} in {x.Statistics.Duration.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s";
            return x.Statistics.Failures.Count == 0 ? line
                : line + " (" + string.Join(", ", x.Statistics.Failures.OrderByDescending(y => y.Value).ThenBy(y => y.Key, StringComparer.Ordinal)
                    .Select(y => $"{y.Key} {y.Value}")) + ")";
        }));
    }

    /// <summary>The content without its refs, the items they name in order of first appearance and where each ref stood.</summary>
    internal static ScriptContent Refs(string content, ScriptCalls calls)
    {
        var text = new StringBuilder(content.Length);
        var indexes = new Dictionary<int, int>();
        List<ToolItem> items = [];
        List<(int, int)> citations = [];
        var (copied, at) = (0, content.IndexOf(calls.RefPrefix, StringComparison.Ordinal));
        while (at >= 0)
        {
            var next = at + calls.RefPrefix.Length;
            if (calls.Ref(content, at) is (var number, var item))
            {
                text.Append(content, copied, at - copied);
                if (!indexes.TryGetValue(number, out var index))
                {
                    indexes[number] = index = items.Count;
                    items.Add(item);
                }
                citations.Add((text.Length, index));
                copied = next = at + calls.RefLength;
            }
            at = content.IndexOf(calls.RefPrefix, next, StringComparison.Ordinal);
        }
        text.Append(content, copied, content.Length - copied);
        return new() { Content = text.ToString(), Items = items, Citations = citations };
    }

    // The longest prefix within the limit's UTF-8 bytes, without a ref cut in half.
    private static string Cut(string text, int bytes, ScriptCalls calls)
    {
        if (Encoding.UTF8.GetByteCount(text) <= bytes) return text;
        // A surrogate pair is 4 bytes; a lone surrogate is written as the 3-byte replacement character.
        var (length, used) = (0, 0);
        while (length < text.Length)
        {
            var pair = char.IsHighSurrogate(text[length]) && length + 1 < text.Length && char.IsLowSurrogate(text[length + 1]);
            var size = pair ? 4 : text[length] < 0x80 ? 1 : text[length] < 0x800 ? 2 : 3;
            if (used + size > bytes) break;
            used += size;
            length += pair ? 2 : 1;
        }
        // A ref the cut would split ends the result before it.
        var split = text.IndexOf(calls.RefPrefix, Math.Max(0, length - calls.RefLength + 1), StringComparison.Ordinal);
        return split >= 0 && split < length ? text[..split] : text[..length];
    }
}

/// <summary>A script's content without its refs, the items the refs named and each ref's offset in the content with its item's index.</summary>
internal sealed record ScriptContent
{
    public required string Content { get; init; }
    public required IReadOnlyList<ToolItem> Items { get; init; }
    public required IReadOnlyList<(int Offset, int Item)> Citations { get; init; }
}
