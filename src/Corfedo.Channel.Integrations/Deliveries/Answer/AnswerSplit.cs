using System.Text;
using System.Text.RegularExpressions;

namespace Corfedo.Channel.Integrations.Deliveries.Answer;

/// <summary>
/// A block of an answer too long for a message and not splittable by its kind, which the provider replaces in its message, as by a note with
/// the block uploaded as a file after the message.
/// </summary>
public sealed record ReplacedBlock
{
    /// <summary>The block's position among the answer's replaced blocks, stable for the same answer.</summary>
    public required int Number { get; init; }
    /// <summary>A file name for the block's content, by its kind and code language.</summary>
    public required string FileName { get; init; }
    public required string Content { get; init; }
}

/// <summary>One message of an answer and the blocks replaced in it.</summary>
public sealed record AnswerMessage
{
    public required string Markdown { get; init; }
    public IReadOnlyList<ReplacedBlock> Replaced { get; init; } = [];
}

/// <summary>
/// Splits answer Markdown into messages of at most a limit of a provider's size measure, which adds up over concatenated text (characters,
/// UTF-16 code units or bytes), by the highest level that fits: heading sections (<c>#</c> to
/// <c>###</c>), then the top-level blocks of a section (paragraphs, lists, quotes, tables, code fences). A code fence longer than a message is
/// split at line boundaries, closed and reopened with its language; a table at row boundaries, repeating its header and alignment rows; a
/// list between items. A section that does not fit in the current message starts the next one. A block that cannot be split this way, such as a line longer than a message, is replaced by the provider's
/// text for it. Messages are cut only between lines, so links and inline formatting are never cut. Blocks are separated by one blank line.
/// </summary>
public static partial class AnswerSplit
{
    private const string Separator = "\n\n";

    [GeneratedRegex(@"^ {0,3}(`{3,}|~{3,})\s*([^\s`]*)")]
    private static partial Regex Fence();

    [GeneratedRegex(@"^ {0,3}(#{1,6})(\s|$)")]
    private static partial Regex Heading();

    [GeneratedRegex(@"^ {0,3}([-*+]|[0-9]{1,9}[.)])(\s|$)")]
    private static partial Regex Item();

    [GeneratedRegex(@"^\s*\|?\s*:?-+:?\s*(\|\s*:?-+:?\s*)*\|?\s*$")]
    private static partial Regex Alignment();

    private enum Kind { Heading, Fence, Table, List, Quote, Paragraph }

    private sealed record Block
    {
        public required Kind Kind { get; init; }
        public required IReadOnlyList<string> Lines { get; init; }
        public int Level { get; init; }
        public string Fence { get; init; } = "";
        public string Language { get; init; } = "";
        public string Text => string.Join('\n', Lines);
    }

    /// <summary>
    /// The messages of an answer, each at most <paramref name="limit"/> by <paramref name="size"/>; <paramref name="replacement"/> gives the text
    /// that replaces a block that cannot be split, which must fit a message.
    /// </summary>
    public static IReadOnlyList<AnswerMessage> Split(string markdown, int limit, Func<string, int> size, Func<ReplacedBlock, string> replacement)
    {
        var messages = new Messages(limit, size);
        foreach (var section in Sections(Blocks(markdown)))
        {
            var text = string.Join(Separator, section.Select(x => x.Text));
            if (size(text) <= limit) { messages.Add(text); continue; }
            // A section longer than a message still starts one.
            messages.Break();
            foreach (var block in section)
            {
                if (size(block.Text) <= limit) { messages.Add(block.Text); continue; }
                if (Pieces(block, limit, size) is { } pieces) { foreach (var piece in pieces) messages.Add(piece); continue; }
                var number = messages.ReplacedCount + 1;
                var replaced = new ReplacedBlock { Number = number, FileName = FileName(block, number), Content = Content(block) };
                messages.Add(replacement(replaced), replaced);
            }
        }
        return messages.Done();
    }

    // Greedy packing of pieces that each fit a message.
    private sealed class Messages(int limit, Func<string, int> size)
    {
        private readonly List<AnswerMessage> _done = [];
        private readonly StringBuilder _text = new();
        private readonly List<ReplacedBlock> _replaced = [];
        private readonly int _separator = size(Separator);
        private int _size;

        public int ReplacedCount { get; private set; }

        public void Add(string piece, ReplacedBlock? replaced = null)
        {
            var pieceSize = size(piece);
            if (_text.Length > 0 && _size + _separator + pieceSize > limit) Flush();
            if (_text.Length > 0)
            {
                _text.Append(Separator);
                _size += _separator;
            }
            _text.Append(piece);
            _size += pieceSize;
            if (replaced is null) return;
            _replaced.Add(replaced);
            ReplacedCount++;
        }

        public void Break()
        {
            if (_text.Length > 0) Flush();
        }

        public IReadOnlyList<AnswerMessage> Done()
        {
            if (_text.Length > 0) Flush();
            return _done;
        }

        private void Flush()
        {
            _done.Add(new() { Markdown = _text.ToString(), Replaced = [.. _replaced] });
            _text.Clear();
            _size = 0;
            _replaced.Clear();
        }
    }

    private static List<Block> Blocks(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        List<Block> blocks = [];
        for (var i = 0; i < lines.Length;)
        {
            var line = lines[i];
            if (line.Trim().Length == 0) { i++; continue; }
            if (Fence().Match(line) is { Success: true } fence)
            {
                var marker = fence.Groups[1].Value;
                var end = i + 1;
                while (end < lines.Length && !Closes(lines[end], marker)) end++;
                end = Math.Min(end + 1, lines.Length);
                blocks.Add(new() { Kind = Kind.Fence, Lines = lines[i..end], Fence = marker, Language = fence.Groups[2].Value });
                i = end;
                continue;
            }
            if (Heading().Match(line) is { Success: true } heading)
            {
                blocks.Add(new() { Kind = Kind.Heading, Lines = [line], Level = heading.Groups[1].Length });
                i++;
                continue;
            }
            if (line.Contains('|') && i + 1 < lines.Length && Alignment().IsMatch(lines[i + 1]) && lines[i + 1].Contains('-'))
            {
                var end = i + 2;
                while (end < lines.Length && lines[end].Trim().Length > 0 && lines[end].Contains('|')) end++;
                blocks.Add(new() { Kind = Kind.Table, Lines = lines[i..end] });
                i = end;
                continue;
            }
            if (Item().IsMatch(line))
            {
                var end = i + 1;
                // A list goes on through items, indented continuation lines and blank lines between them.
                while (end < lines.Length)
                {
                    if (lines[end].Trim().Length == 0)
                    {
                        var next = end + 1;
                        while (next < lines.Length && lines[next].Trim().Length == 0) next++;
                        if (next < lines.Length && (Item().IsMatch(lines[next]) || lines[next].StartsWith("  ", StringComparison.Ordinal))) { end = next; continue; }
                        break;
                    }
                    if (Item().IsMatch(lines[end]) || lines[end].StartsWith("  ", StringComparison.Ordinal) || !Starts(lines[end])) { end++; continue; }
                    break;
                }
                blocks.Add(new() { Kind = Kind.List, Lines = lines[i..end] });
                i = end;
                continue;
            }
            var kind = line.TrimStart().StartsWith('>') ? Kind.Quote : Kind.Paragraph;
            var stop = i + 1;
            while (stop < lines.Length && lines[stop].Trim().Length > 0 && !Starts(lines[stop])) stop++;
            blocks.Add(new() { Kind = kind, Lines = lines[i..stop] });
            i = stop;
        }
        return blocks;
    }

    // Whether a line starts a block of its own, ending the paragraph before it.
    private static bool Starts(string line) => Fence().IsMatch(line) || Heading().IsMatch(line) || Item().IsMatch(line);

    private static bool Closes(string line, string marker)
    {
        var trimmed = line.TrimStart(' ');
        if (line.Length - trimmed.Length > 3) return false;
        var run = trimmed.Length - trimmed.TrimStart(marker[0]).Length;
        return run >= marker.Length && trimmed[run..].Trim().Length == 0;
    }

    // Sections start at headings of levels 1 to 3; text before the first heading is a section of its own.
    private static List<List<Block>> Sections(List<Block> blocks)
    {
        List<List<Block>> sections = [];
        foreach (var block in blocks)
        {
            if (sections.Count == 0 || block is { Kind: Kind.Heading, Level: <= 3 }) sections.Add([]);
            sections[^1].Add(block);
        }
        return sections;
    }

    // A block longer than a message split by its kind into pieces that each fit one; null when it cannot be.
    private static List<string>? Pieces(Block block, int limit, Func<string, int> size) => block.Kind switch
    {
        Kind.Fence => Pack(block.Lines[0], [.. block.Lines.Skip(1).Take(block.Lines.Count - (Closes(block.Lines[^1], block.Fence) && block.Lines.Count > 1 ? 2 : 1))],
            block.Fence, limit, size),
        Kind.Table when block.Lines.Count > 2 => Pack(block.Lines[0] + "\n" + block.Lines[1], [.. block.Lines.Skip(2)], null, limit, size),
        Kind.List => Pack(null, Items(block.Lines), null, limit, size),
        _ => null
    };

    // Packs units between a repeated head and an optional closing line; null when there are none or one does not fit even alone.
    private static List<string>? Pack(string? head, IReadOnlyList<string> units, string? closing, int limit, Func<string, int> size)
    {
        if (units.Count == 0) return null;
        var newline = size("\n");
        var fixedSize = (head is null ? 0 : size(head) + newline) + (closing is null ? 0 : size(closing) + newline);
        List<string> pieces = [];
        List<string> current = [];
        var total = fixedSize;
        foreach (var unit in units)
        {
            var unitSize = size(unit);
            if (fixedSize + unitSize > limit) return null;
            if (current.Count > 0 && total + unitSize + newline > limit)
            {
                pieces.Add(Join(head, current, closing));
                (current, total) = ([], fixedSize);
            }
            current.Add(unit);
            total += unitSize + newline;
        }
        if (current.Count > 0) pieces.Add(Join(head, current, closing));
        return pieces;
    }

    private static string Join(string? head, List<string> units, string? closing)
    {
        var text = new StringBuilder();
        if (head is not null) text.Append(head).Append('\n');
        text.AppendJoin('\n', units);
        if (closing is not null) text.Append('\n').Append(closing);
        return text.ToString();
    }

    // A list's top-level items, each with its continuation lines.
    private static List<string> Items(IReadOnlyList<string> lines)
    {
        var indent = lines[0].Length - lines[0].TrimStart(' ').Length;
        List<string> items = [];
        foreach (var line in lines)
            if (items.Count == 0 || (Item().IsMatch(line) && line.Length - line.TrimStart(' ').Length <= indent)) items.Add(line);
            else items[^1] += "\n" + line;
        return items;
    }

    // A fence's code, or the block as written when the fence holds none.
    private static string Content(Block block) => block.Kind == Kind.Fence
        && string.Join('\n', block.Lines.Skip(1).Take(block.Lines.Count - (Closes(block.Lines[^1], block.Fence) && block.Lines.Count > 1 ? 2 : 1))) is { Length: > 0 } code
        ? code
        : block.Text;

    private static string FileName(Block block, int number) =>
        $"answer-part-{number}.{(block.Kind == Kind.Fence ? Extension(block.Language) : "md")}";

    private static string Extension(string language) => language.ToLowerInvariant() switch
    {
        "" or "text" or "plaintext" => "txt",
        "csharp" or "c#" or "cs" => "cs",
        "typescript" or "ts" => "ts",
        "tsx" => "tsx",
        "javascript" or "js" => "js",
        "python" or "py" => "py",
        "rust" or "rs" => "rs",
        "go" or "golang" => "go",
        "java" => "java",
        "kotlin" or "kt" => "kt",
        "bash" or "sh" or "shell" or "zsh" => "sh",
        "sql" => "sql",
        "json" => "json",
        "yaml" or "yml" => "yaml",
        "xml" => "xml",
        "html" => "html",
        "css" => "css",
        "markdown" or "md" => "md",
        "diff" or "patch" => "diff",
        _ => "txt"
    };
}
