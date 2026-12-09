using System.Text;
using System.Text.RegularExpressions;

namespace Corfedo.Channel.Integrations.Deliveries.Answer;

/// <summary>
/// The link rules of answer Markdown in a chat provider, applied outside code. Links to <c>http</c> and <c>https</c> stay; every other link, a
/// citation (<c>cite:</c>), an artifact (<c>artifact:</c>), a relative or filesystem path, a <c>file:</c> URL or any other scheme, becomes its
/// label, and an autolink of another scheme its text without the scheme. A citation written without a label (<c>[cite:c7]</c>) is removed;
/// citations are listed with the answer. A provider that marks citations in the text gives each target a number: a citation then keeps its
/// label followed by <c>[n]</c>, and one without a label becomes <c>[n]</c>. An image becomes a link to its source when that is <c>http</c> or <c>https</c>, otherwise its alt text. A
/// link reference definition with another destination is removed. Code spans and fenced code stay as written.
/// </summary>
public static partial class AnswerMarkdown
{
    [GeneratedRegex(@"^ {0,3}(`{3,}|~{3,})")]
    private static partial Regex FenceOpen();

    [GeneratedRegex(@"^ {0,3}\[[^\]]+\]:\s*(\S+)")]
    private static partial Regex Definition();

    [GeneratedRegex(@"^c[1-9][0-9]{0,8}(?::[1-9][0-9]{0,8}(?:-[1-9][0-9]{0,8})?)?$", RegexOptions.CultureInvariant)]
    private static partial Regex CitationTarget();

    [GeneratedRegex(@"\]\(\s*cite:([^\s)]*)\s*\)|\[cite:([^\s\]]*)\](?!\()", RegexOptions.CultureInvariant)]
    private static partial Regex CitationLink();

    /// <summary>The answer with the link rules applied; <paramref name="citation"/> numbers the citation targets to mark, null for none.</summary>
    public static string Links(string markdown, Func<string, int?>? citation = null)
    {
        List<string> output = [];
        string? fence = null;
        foreach (var line in markdown.Split('\n'))
        {
            if (fence is not null)
            {
                if (Closes(line, fence)) fence = null;
                output.Add(line);
            }
            else if (FenceOpen().Match(line) is { Success: true } open)
            {
                fence = open.Groups[1].Value;
                output.Add(line);
            }
            else if (Definition().Match(line) is not { Success: true } definition || Web(definition.Groups[1].Value.Trim('<', '>')))
            {
                var inline = new StringBuilder(line.Length);
                Inline(line, inline, citation);
                output.Add(inline.ToString());
            }
        }
        return string.Join('\n', output);
    }

    /// <summary>
    /// How much of a streaming answer the link rules can be applied to without the result changing as more text arrives: everything before
    /// a construct still open at its end, such as a link or code span not closed yet, or a last line that may become a fence or a definition,
    /// and the spaces before it.
    /// </summary>
    public static int Settled(string markdown)
    {
        var lineStart = markdown.LastIndexOf('\n') + 1;
        string? fence = null;
        foreach (var line in markdown[..lineStart].Split('\n'))
            if (fence is not null) { if (Closes(line, fence)) fence = null; }
            else if (FenceOpen().Match(line) is { Success: true } open) fence = open.Groups[1].Value;
        if (fence is not null) return markdown.Length;
        var last = markdown[lineStart..];
        var trimmed = last.TrimStart(' ');
        if (trimmed.Length == 0 || trimmed[0] is '`' or '~' or '[') return lineStart;
        // Spaces before the end are held back too: a citation without a label that follows removes the space before it.
        var end = Open(last);
        while (end > 0 && last[end - 1] == ' ') end--;
        return lineStart + end;
    }

    /// <summary>The distinct citation targets of an answer outside code, in order of first appearance: a key, optionally with lines.</summary>
    public static IReadOnlyList<string> Citations(string markdown)
    {
        List<string> targets = [];
        string? fence = null;
        foreach (var line in markdown.Split('\n'))
        {
            if (fence is not null) { if (Closes(line, fence)) fence = null; continue; }
            if (FenceOpen().Match(line) is { Success: true } open) { fence = open.Groups[1].Value; continue; }
            foreach (var part in OutsideCode(line))
                foreach (Match match in CitationLink().Matches(part))
                {
                    var target = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
                    if (CitationTarget().IsMatch(target) && !targets.Contains(target)) targets.Add(target);
                }
        }
        return targets;
    }

    private static bool Closes(string line, string fence)
    {
        var trimmed = line.TrimStart(' ');
        if (line.Length - trimmed.Length > 3) return false;
        var run = trimmed.Length - trimmed.TrimStart(fence[0]).Length;
        return run >= fence.Length && trimmed[run..].Trim().Length == 0;
    }

    // The parts of a line outside code spans.
    private static IEnumerable<string> OutsideCode(string line)
    {
        var start = 0;
        for (var i = 0; i < line.Length;)
        {
            if (line[i] == '\\') { i += 2; continue; }
            if (line[i] != '`') { i++; continue; }
            var run = Run(line, i, '`');
            var close = CloseSpan(line, i + run, run);
            if (close < 0) { i += run; continue; }
            yield return line[start..i];
            start = i = close + run;
        }
        yield return line[start..];
    }

    // Where a line's last construct still open starts, or the line's length when none is open.
    private static int Open(string line)
    {
        var open = line.Length;
        for (var i = 0; i < line.Length;)
        {
            switch (line[i])
            {
                case '\\':
                    if (i + 1 >= line.Length) return Math.Min(open, i);
                    i += 2;
                    continue;
                case '`':
                    var run = Run(line, i, '`');
                    var close = CloseSpan(line, i + run, run);
                    if (close < 0) return Math.Min(open, i);
                    i = close + run;
                    continue;
                case '[':
                    var start = i > 0 && line[i - 1] == '!' ? i - 1 : i;
                    if (Link(line, i) is not { } end) return Math.Min(open, start);
                    i = end;
                    continue;
                case '!' when i == line.Length - 1:
                    // It may start an image.
                    return Math.Min(open, i);
                case '<':
                    var gt = line.IndexOf('>', i + 1);
                    if (gt < 0 && Autolink(line[(i + 1)..], partial: true)) return Math.Min(open, i);
                    i++;
                    continue;
                default:
                    i++;
                    continue;
            }
        }
        return open;
    }

    // Applies the link rules to one line outside fenced code.
    private static void Inline(string line, StringBuilder output, Func<string, int?>? citation)
    {
        for (var i = 0; i < line.Length;)
        {
            var c = line[i];
            if (c == '\\' && i + 1 < line.Length) { output.Append(line, i, 2); i += 2; continue; }
            if (c == '`')
            {
                var run = Run(line, i, '`');
                var close = CloseSpan(line, i + run, run);
                var end = close < 0 ? i + run : close + run;
                output.Append(line, i, end - i);
                i = end;
                continue;
            }
            if (c == '<' && line.IndexOf('>', i + 1) is var gt and > 0 && Autolink(line[(i + 1)..gt], partial: false))
            {
                var target = line[(i + 1)..gt];
                var rest = target[(target.IndexOf(':') + 1)..];
                if (Web(target)) output.Append(line, i, gt + 1 - i);
                else output.Append(rest.StartsWith("//", StringComparison.Ordinal) ? rest[2..] : rest);
                i = gt + 1;
                continue;
            }
            var image = c == '!' && i + 1 < line.Length && line[i + 1] == '[';
            if ((c == '[' || image) && Parse(line, image ? i + 1 : i) is { } link)
            {
                if (link.Destination is null)
                {
                    // A bracketed text that is no inline link: a citation without a label goes or becomes its mark, anything else stays.
                    var target = link.Label.StartsWith("cite:", StringComparison.Ordinal) ? link.Label[5..] : "";
                    if (CitationTarget().IsMatch(target))
                    {
                        if (citation?.Invoke(target) is { } number) output.Append('[').Append(number.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(']');
                        else if (output.Length > 0 && output[^1] == ' ') output.Length--;
                    }
                    else output.Append(line, i, link.End - i);
                }
                else if (Web(link.Destination))
                {
                    if (image) output.Append('[').Append(link.Label).Append("](").Append(line, link.DestinationStart, link.End - 1 - link.DestinationStart).Append(')');
                    else output.Append(line, i, link.End - i);
                }
                else
                {
                    var label = new StringBuilder();
                    Inline(link.Label, label, citation);
                    output.Append(label);
                    if (link.Destination.StartsWith("cite:", StringComparison.Ordinal) && CitationTarget().IsMatch(link.Destination[5..])
                        && citation?.Invoke(link.Destination[5..]) is { } number)
                        output.Append(" [").Append(number.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(']');
                }
                i = link.End;
                continue;
            }
            output.Append(c);
            i++;
        }
    }

    private sealed record Parsed
    {
        public required string Label { get; init; }
        public string? Destination { get; init; }
        public int DestinationStart { get; init; }
        public required int End { get; init; }
    }

    // A bracketed label at i, and its inline destination when one follows; null when the label is not closed on the line.
    private static Parsed? Parse(string line, int i)
    {
        var close = LabelEnd(line, i);
        if (close < 0) return null;
        var label = line[(i + 1)..close];
        if (close + 1 >= line.Length || line[close + 1] != '(') return new() { Label = label, End = close + 1 };
        var end = DestinationEnd(line, close + 2);
        if (end < 0) return new() { Label = label, End = close + 1 };
        var inner = line[(close + 2)..end].Trim();
        var destination = inner.StartsWith('<') && inner.IndexOf('>') is var gt and > 0 ? inner[1..gt] : inner.Split(' ', 2)[0];
        return new() { Label = label, Destination = destination, DestinationStart = close + 2, End = end + 1 };
    }

    // The end of a complete link at i, or null while it may still change: its label or destination is not closed, or a label ends the line.
    private static int? Link(string line, int i)
    {
        var close = LabelEnd(line, i);
        if (close < 0 || close + 1 >= line.Length) return null;
        if (line[close + 1] != '(') return close + 1;
        var end = DestinationEnd(line, close + 2);
        return end < 0 ? null : end + 1;
    }

    private static int LabelEnd(string line, int i)
    {
        var depth = 0;
        for (var j = i; j < line.Length; j++)
        {
            if (line[j] == '\\') { j++; continue; }
            if (line[j] == '`')
            {
                var run = Run(line, j, '`');
                var close = CloseSpan(line, j + run, run);
                if (close >= 0) { j = close + run - 1; continue; }
            }
            if (line[j] == '[') depth++;
            else if (line[j] == ']' && --depth == 0) return j;
        }
        return -1;
    }

    private static int DestinationEnd(string line, int start)
    {
        var depth = 0;
        for (var j = start; j < line.Length; j++)
        {
            if (line[j] == '\\') { j++; continue; }
            if (line[j] == '(') depth++;
            else if (line[j] == ')' && depth-- == 0) return j;
        }
        return -1;
    }

    private static int Run(string line, int i, char c)
    {
        var j = i;
        while (j < line.Length && line[j] == c) j++;
        return j - i;
    }

    // The start of a backtick run of exactly the given length after start, closing a code span; -1 when there is none.
    private static int CloseSpan(string line, int start, int length)
    {
        for (var j = start; j < line.Length;)
        {
            if (line[j] != '`') { j++; continue; }
            var run = Run(line, j, '`');
            if (run == length) return j;
            j += run;
        }
        return -1;
    }

    // An autolink's content: a scheme of letters, digits, '+', '.' or '-' starting with a letter, a colon and no spaces; partial accepts
    // content still being written.
    private static bool Autolink(string content, bool partial)
    {
        var colon = content.IndexOf(':');
        var scheme = colon < 0 ? (partial ? content : "") : content[..colon];
        if (scheme.Length == 0 && !(partial && content.Length == 0)) return false;
        if (scheme.Length > 0 && (!char.IsAsciiLetter(scheme[0]) || scheme.Any(x => !char.IsAsciiLetterOrDigit(x) && x is not ('+' or '.' or '-')))) return false;
        return !content.Any(char.IsWhiteSpace) && (partial || colon > 0);
    }

    private static bool Web(string destination) =>
        destination.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || destination.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
}
