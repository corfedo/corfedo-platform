using System.Globalization;
using System.Text;
using Corfedo.Ai.Runs.Tools;
using Corfedo.Data.Entities.Ai;
using Corfedo.Tools.Text;

namespace Corfedo.Ai.Files.Tools;

/// <summary>
/// The results of the file tools: text for direct calls, records for scripts, and typed failures. A read returns at most 64 KiB, cut as
/// read_file cuts.
/// </summary>
internal static class FileResults
{
    public const int MaximumReadBytes = 64 * 1024;

    /// <summary>The part of a version a read returns: the lines asked for, cut at the read limit, and where a cut read continues.</summary>
    public sealed record Window
    {
        public int? Start { get; init; }
        public int? End { get; init; }
        public required string Text { get; init; }
        public required bool Truncated { get; init; }
        public int? NextLine { get; init; }
    }

    public static Window Cut(string content, int lineCount, int? startLine, int? endLine)
    {
        var start = startLine ?? 1;
        var end = Math.Min(endLine ?? lineCount, lineCount);
        if (start > end) return new() { Text = "", Truncated = false };
        var offset = 0;
        for (var line = 1; line < start; line++) offset = content.IndexOf('\n', offset) + 1;
        var (text, used) = (new StringBuilder(), 0);
        for (var line = start; line <= end; line++)
        {
            var next = content.IndexOf('\n', offset);
            var length = (next < 0 ? content.Length : next + 1) - offset;
            var bytes = Encoding.UTF8.GetByteCount(content.AsSpan(offset, length));
            if (used + bytes > MaximumReadBytes)
            {
                // A line longer than the limit is cut inside; the next read starts after it.
                if (line == start)
                {
                    text.Append(Prefix(content.AsSpan(offset, length), MaximumReadBytes));
                    return new() { Start = start, End = start, Text = text.ToString(), Truncated = true, NextLine = start < lineCount ? start + 1 : null };
                }
                return new() { Start = start, End = line - 1, Text = text.ToString(), Truncated = true, NextLine = line };
            }
            text.Append(content, offset, length);
            used += bytes;
            offset += length;
        }
        return new() { Start = start, End = end, Text = text.ToString(), Truncated = false };
    }

    // The longest prefix within the bytes, without splitting a surrogate pair.
    private static string Prefix(ReadOnlySpan<char> text, int bytes)
    {
        var (length, used) = (0, 0);
        while (length < text.Length)
        {
            var pair = char.IsHighSurrogate(text[length]) && length + 1 < text.Length && char.IsLowSurrogate(text[length + 1]);
            var size = pair ? 4 : text[length] < 0x80 ? 1 : text[length] < 0x800 ? 2 : 3;
            if (used + size > bytes) break;
            used += size;
            length += pair ? 2 : 1;
        }
        return text[..length].ToString();
    }

    // "3 files" with one line per file: path, version, media type, lines, size and when it was written.
    public static string ListText(IReadOnlyList<ConversationFileEntry> files, int total, int page)
    {
        var text = new StringBuilder();
        text.Append(Number(total)).Append(total == 1 ? " file" : " files");
        if (total > FileTools.PageSize) text.Append(", page ").Append(Number(page)).Append(" of ").Append(Number((total + FileTools.PageSize - 1) / FileTools.PageSize));
        text.Append('\n');
        foreach (var file in files)
            ToolText.Name(text, file.Path).Append("\tv").Append(Number(file.Version)).Append('\t').Append(file.MediaType).Append('\t')
                .Append(Number(file.LineCount)).Append(file.LineCount == 1 ? " line\t" : " lines\t").Append(ToolText.Size(file.Size)).Append('\t')
                .Append(file.WrittenAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)).Append('\n');
        if (page * FileTools.PageSize < total) text.Append("continue with page ").Append(Number(page + 1)).Append('\n');
        return text.ToString();
    }

    public static FilesListResult ListRecord(IReadOnlyList<ConversationFileEntry> files, int total, int page) => new()
    {
        Files = [.. files.Select(x => new FileEntryRecord
        {
            Path = x.Path, Version = x.Version, MediaType = x.MediaType, Lines = x.LineCount, Size = x.Size, WrittenAt = x.WrittenAt
        })],
        Total = total, NextPage = page * FileTools.PageSize < total ? page + 1 : null
    };

    // "notes.md version 3 (text/markdown, lines 1-40 of 120, truncated)", the numbered lines and where a cut read continues.
    public static string ReadText(WorkspaceFile file, Window window)
    {
        var text = ToolText.Name(new StringBuilder(), file.Path).Append(" version ").Append(Number(file.Version)).Append(" (").Append(file.MediaType).Append(", ");
        text.Append(window.Start is { } first && window.End is { } last && last >= first
            ? $"lines {Number(first)}-{Number(last)} of {Number(file.LineCount)}"
            : $"{Number(file.LineCount)} lines");
        if (window.Truncated) text.Append(", truncated");
        text.Append(")\n");
        if (window.Start is { } start) ToolText.NumberedLines(text, start, window.Text, cutAfter: window.Truncated && !window.Text.EndsWith('\n'));
        if (window.NextLine is { } next) text.Append("continue with start_line ").Append(Number(next)).Append('\n');
        return text.ToString();
    }

    public static FilesReadResult ReadRecord(WorkspaceFile file, Window window) => new()
    {
        Path = file.Path, Version = file.Version, MediaType = file.MediaType, StartLine = window.Start, EndLine = window.End, LineCount = file.LineCount,
        Truncated = window.Truncated, NextLine = window.NextLine, Content = window.Text
    };

    // "wrote notes.md version 4 (120 lines, 4 KiB)", the replacements of an edit and the keys that name no evidence.
    public static string WrittenText(FileWritten written)
    {
        var text = ToolText.Name(new StringBuilder("wrote "), written.Path).Append(" version ").Append(Number(written.Version)).Append(" (")
            .Append(Number(written.LineCount)).Append(written.LineCount == 1 ? " line, " : " lines, ").Append(ToolText.Size(written.Size)).Append(")\n");
        if (written.Replacements is { } replacements)
            text.Append(Number(replacements)).Append(replacements == 1 ? " replacement\n" : " replacements\n");
        if (written.Unresolved.Count > 0)
            text.Append("these cite: keys name no evidence of this conversation; fix them with files_edit: ").Append(string.Join(", ", written.Unresolved)).Append('\n');
        return text.ToString();
    }

    public static FilesWriteResult WrittenRecord(FileWritten written) => new()
    {
        Path = written.Path, Version = written.Version, Lines = written.LineCount, Size = written.Size, Replacements = written.Replacements,
        Unresolved = written.Unresolved
    };

    // "returned report.md version 3 as the artifact Dependency report (text/markdown)".
    public static string ReturnedText(ArtifactReturned returned) =>
        ToolText.Name(new StringBuilder("returned "), returned.Path).Append(" version ").Append(Number(returned.Version)).Append(" as the artifact ")
            .Append(returned.Name).Append(" (").Append(returned.MediaType).Append(")\n").ToString();

    public static ToolFailure Failure(FileRefusal refusal) => ToolFailure.Of(refusal.Code, refusal.Message) with { CurrentVersion = refusal.CurrentVersion };

    public static ToolFailure NotFound(string path, int? version) => ToolFailure.Of(FileRefusal.NotFound, version is { } wanted
        ? $"{path} has no version {wanted.ToString(CultureInfo.InvariantCulture)}; files_list shows the current versions."
        : $"{path} does not exist; files_list shows the files of this conversation.");

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
}
