using System.Globalization;
using System.Text;

namespace Corfedo.Tools.Text;

/// <summary>
/// The plain-text form of tool results. Search hits are grouped under one header per repository and revision in the order of each group's
/// best hit. Source lines carry their one-based number and a tab, so lines can be cited without counting; a matched search line has a
/// colon after its number. An item starts with its citation key in brackets when the caller assigns keys. Strings from repositories are
/// data: control characters other than tab are escaped.
/// </summary>
public static partial class ToolText
{
    public sealed record Hit
    {
        public string? Cite { get; init; }
        public required string Repository { get; init; }
        public string? Revision { get; init; }
        // The path with its kind and name for a symbol; null for a repository hit.
        public string? Title { get; init; }
        public IReadOnlyList<Lines> Excerpts { get; init; } = [];
        public bool Truncated { get; init; }
    }

    public sealed record Lines
    {
        public required int Start { get; init; }
        public required string Text { get; init; }
        // One-based lines holding a match.
        public IReadOnlySet<int> Matched { get; init; } = EmptyLines;
        // The text starts inside its first line or ends inside its last line.
        public bool CutBefore { get; init; }
        public bool CutAfter { get; init; }
    }

    private static readonly IReadOnlySet<int> EmptyLines = new HashSet<int>();

    /// <summary>
    /// A repository the caller can access: its canonical name, whether its code is readable and, when it has a serving build, the indexed ref
    /// selector, short revision and commit date.
    /// </summary>
    public sealed record Repository
    {
        public required string Name { get; init; }
        public bool CodeReadable { get; init; } = true;
        public string? Ref { get; init; }
        public string? Revision { get; init; }
        public DateTimeOffset? CommittedAt { get; init; }
    }

    // The number of matching repositories and, when they span pages, the positions on this one; then one line per repository: its name and
    // the ref selector (HEAD, refs/heads/main, refs/tags/v1, a commit SHA) and revision it serves, and whether its code cannot be read.
    public static string Repositories(IReadOnlyList<Repository> repositories, long total, long start, string? continuation)
    {
        var text = new StringBuilder();
        if (total == 0) text.Append("no repositories");
        else text.Append(Number(total)).Append(total == 1 ? " repository" : " repositories");
        if (repositories.Count == 0 && total != 0) text.Append(", none on this page");
        else if (repositories.Count != 0 && (start != 0 || continuation is not null))
            text.Append(", ").Append(Number(start + 1)).Append('-').Append(Number(start + repositories.Count)).Append(" on this page");
        text.Append('\n');
        foreach (var repository in repositories)
        {
            Safe(text, repository.Name);
            if (repository.Ref is null) text.Append(" not indexed");
            else Safe(text.Append(' '), repository.Ref).Append(" revision ").Append(repository.Revision);
            if (repository.Ref is not null && repository.CommittedAt is { } committed)
                text.Append(" committed ").Append(committed.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
            if (!repository.CodeReadable) text.Append(", no code access");
            text.Append('\n');
        }

        Continuation(text, continuation);
        return text.ToString();
    }

    /// <param name="dependencies">Per repository, the package versions behind its depends_on: matches, shown on its header.</param>
    /// <param name="unsearched">The query's texts that were not searched, listed in quotes on the line after the status.</param>
    public static string Search(IReadOnlyList<Hit> hits, string status, string? continuation, IReadOnlyDictionary<string, string>? dependencies = null,
        IReadOnlyList<string>? unsearched = null)
    {
        var text = new StringBuilder();
        text.Append("status: ").Append(status).Append('\n');
        if (unsearched is { Count: > 0 })
        {
            text.Append("not searched (only short or common words; quote to match exactly): ");
            for (var i = 0; i < unsearched.Count; i++)
                Safe(text.Append(i == 0 ? "\"" : ", \""), unsearched[i]).Append('"');
            text.Append('\n');
        }

        if (hits.Count == 0) text.Append("no results\n");
        Hits(text, hits, dependencies);
        Continuation(text, continuation);
        return text.ToString();
    }

    /// <summary>
    /// The uses of an identifier: on the first page a line with how many repositories declare it and the declarations, then the files
    /// with uses, a repository that declares a symbol of that name itself marked so the reader can tell same-named symbols apart.
    /// </summary>
    public static string Usages(string name, string status, string? declared, IReadOnlyList<Hit> declarations, IReadOnlyList<Hit> uses,
        IReadOnlySet<string> declaring, bool declaringExact, string? continuation)
    {
        var text = new StringBuilder();
        text.Append("status: ").Append(status).Append('\n');
        if (declared is not null)
        {
            Safe(text.Append("declarations of "), name).Append(": ").Append(declared).Append('\n');
            Hits(text, declarations);
        }

        Safe(text.Append("uses of "), name).Append(uses.Count == 0 ? ": none found\n" : ", files in repository order:\n");
        var mark = "declares its own " + name;
        Hits(text, uses, declaring.ToDictionary(x => x, _ => mark, StringComparer.Ordinal));
        if (uses.Count > 0 && !declaringExact)
            Safe(text.Append("unmarked repositories may also declare their own "), name).Append('\n');
        Continuation(text, continuation);
        return text.ToString();
    }

    private static void Hits(StringBuilder text, IReadOnlyList<Hit> hits, IReadOnlyDictionary<string, string>? details = null)
    {
        foreach (var group in hits.GroupBy(x => (x.Repository, x.Revision)))
        {
            Header(text, group.Key.Repository, group.Key.Revision, details?.GetValueOrDefault(group.Key.Repository));
            foreach (var hit in group)
            {
                Safe(Cite(text, hit.Cite), hit.Title ?? "repository").Append('\n');
                for (var i = 0; i < hit.Excerpts.Count; i++)
                {
                    var excerpt = hit.Excerpts[i];
                    // An ellipsis line stands for skipped lines; an excerpt that continues on the next line follows directly.
                    if (i > 0 && excerpt.Start != LastLine(hit.Excerpts[i - 1]) + 1) text.Append("…\n");
                    Numbered(text, excerpt.Start, excerpt.Text, excerpt.CutBefore, excerpt.CutAfter, excerpt.Matched);
                }

                if (hit.Truncated) text.Append("… more matches in this file\n");
            }
        }
    }

    /// <summary>A read file. Content is null when the file is not UTF-8 text; next line is where a cut read continues.</summary>
    public sealed record File
    {
        public string? Cite { get; init; }
        public required string Repository { get; init; }
        public string? Revision { get; init; }
        public required string Path { get; init; }
        public string? Language { get; init; }
        public int? Start { get; init; }
        public int? End { get; init; }
        public required int LineCount { get; init; }
        public bool Truncated { get; init; }
        public int? NextLine { get; init; }
        public string? Content { get; init; }
        /// <summary>The size of a file whose content is not stored because it is above the file limit.</summary>
        public long? OmittedBytes { get; init; }
    }

    public static string Read(File file)
    {
        var text = new StringBuilder();
        Header(text, file.Repository, file.Revision);
        Safe(Cite(text, file.Cite), file.Path);
        var details = new List<string>();
        if (file.Language is not null) details.Add(file.Language);
        if (file.OmittedBytes is { } omitted)
        {
            details.Add($"{Size(omitted)}, content not stored: above the file size limit");
            Safe(text.Append(" ("), string.Join(", ", details)).Append(")\n");
            return text.ToString();
        }

        details.Add(file.Start is { } first && file.End is { } last && last >= first
            ? $"lines {Number(first)}-{Number(last)} of {Number(file.LineCount)}"
            : $"{Number(file.LineCount)} lines");
        if (file.Content is null) details.Add("not UTF-8 text");
        else if (file.Truncated) details.Add("truncated");
        Safe(text.Append(" ("), string.Join(", ", details)).Append(")\n");
        if (file.Content is not null) Numbered(text, file.Start ?? 1, file.Content, cutBefore: false,
            cutAfter: file.Truncated && !file.Content.EndsWith('\n'), EmptyLines);
        if (file.NextLine is { } next)
            text.Append("continue with start_line ").Append(Number(next)).Append('\n');
        return text.ToString();
    }

    /// <summary>A directory entry: its path from the repository root, and its size in bytes when it is a file.</summary>
    public sealed record Entry
    {
        public required string Path { get; init; }
        public required bool Directory { get; init; }
        public long Size { get; init; }
    }

    // The directory with the number of entries on the page, then one line per entry in the engine's order: its name within the directory,
    // with a trailing slash for a directory and its size for a file. The engine returns no total, only whether more pages follow. A page the
    // engine cut short starts with its status.
    public static string Tree(string? cite, string repository, string? revision, string directory, IReadOnlyList<Entry> entries, string? status,
        string? continuation)
    {
        var text = new StringBuilder();
        if (status is not null) text.Append("status: ").Append(status).Append('\n');
        Header(text, repository, revision);
        Safe(Cite(text, cite), directory).Append("/ (")
            .Append(Number(entries.Count)).Append(entries.Count == 1 ? " entry" : " entries")
            .Append(continuation is null ? "" : " on this page, more follow").Append(")\n");
        var prefix = directory.Length == 0 ? 0 : directory.Length + 1;
        foreach (var entry in entries)
        {
            Safe(text, entry.Path.Length > prefix ? entry.Path[prefix..] : entry.Path);
            if (entry.Directory) text.Append('/');
            else text.Append('\t').Append(Size(entry.Size));
            text.Append('\n');
        }

        Continuation(text, continuation);
        return text.ToString();
    }

    /// <summary>Lines of text with their numbers as a read shows them, an ellipsis where a cut ends the last line.</summary>
    public static StringBuilder NumberedLines(StringBuilder text, int start, string content, bool cutAfter)
    {
        Numbered(text, start, content, cutBefore: false, cutAfter, EmptyLines);
        return text;
    }

    /// <summary>A name or path with control characters escaped.</summary>
    public static StringBuilder Name(StringBuilder text, string value) => Safe(text, value);

    // Bytes below 1 KiB, otherwise whole KiB or MiB.
    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{Number(bytes)} B",
        < 1024 * 1024 => $"{Math.Round(bytes / 1024d, MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture)} KiB",
        _ => $"{Math.Round(bytes / (1024d * 1024), MidpointRounding.AwayFromZero).ToString(CultureInfo.InvariantCulture)} MiB"
    };

    private static void Header(StringBuilder text, string repository, string? revision, string? details = null)
    {
        Safe(text.Append("## "), repository);
        if (revision is not null) text.Append(" revision ").Append(revision);
        if (details is not null) Safe(text.Append(" ("), details).Append(')');
        text.Append('\n');
    }

    private static StringBuilder Cite(StringBuilder text, string? cite) => cite is null ? text : text.Append('[').Append(cite).Append("] ");

    private static void Continuation(StringBuilder text, string? continuation)
    {
        if (continuation is not null) text.Append("continuation: ").Append(continuation).Append('\n');
    }

    // The first line plus the line breaks within the text; a final line break ends the last line.
    private static int LastLine(Lines lines) => lines.Start + (lines.Text.EndsWith('\n') ? lines.Text[..^1] : lines.Text).Count(x => x == '\n');

    // Each line with its number, and a colon after the number of a matched line. A text cut inside its first or last line has an ellipsis
    // where the line is cut.
    private static void Numbered(StringBuilder text, int start, string content, bool cutBefore, bool cutAfter, IReadOnlySet<int> matched)
    {
        if (content.Length == 0) return;
        var complete = content.EndsWith('\n');
        var lines = (complete ? content[..^1] : content).Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            text.Append(Number(start + i));
            if (matched.Contains(start + i)) text.Append(':');
            text.Append('\t');
            if (cutBefore && i == 0) text.Append('…');
            Safe(text, lines[i].TrimEnd('\r'));
            if (cutAfter && i == lines.Length - 1) text.Append('…');
            text.Append('\n');
        }
    }

    // Repository content and names must not carry control sequences or break the layout; a tab keeps its meaning.
    private static StringBuilder Safe(StringBuilder text, string value)
    {
        foreach (var character in value)
        {
            if (char.IsControl(character) && character != '\t')
                text.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
            else text.Append(character);
        }

        return text;
    }

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);
}
