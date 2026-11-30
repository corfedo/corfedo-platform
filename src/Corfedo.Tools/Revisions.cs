using Corfedo.Contracts.Search;

namespace Corfedo.Tools;

public static class Revisions
{
    public const int ShortLength = 12;

    // The first characters of a commit SHA, which reads accept as a revision prefix.
    public static string? Short(string? revision) => revision is { Length: > ShortLength } ? revision[..ShortLength] : revision;

    // One-based inclusive lines; an empty range has none.
    public static (int? Start, int? End) Lines(CodeLineRange? lines) =>
        lines is { } range && range.End >= range.Start && range.Start > 0 ? ((int)range.Start, (int)range.End) : (null, null);

    public static ToolLines[] Range(int? start, int? end) => start is { } first && end is { } last ? [new() { Start = first, End = last }] : [];
    public static ToolLines[] Range((int? Start, int? End) lines) => Range(lines.Start, lines.End);
}
