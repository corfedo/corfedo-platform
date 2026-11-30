using System.ComponentModel;

namespace Corfedo.Tools.Records;

/// <summary>read_file: the file's lines that were read and where a cut read continues.</summary>
public sealed record ReadFileResult
{
    public required string Ref { get; init; }
    public required string Repository { get; init; }
    public string? Revision { get; init; }
    public required string Path { get; init; }
    public string? Language { get; init; }
    public int? StartLine { get; init; }
    public int? EndLine { get; init; }
    public required int LineCount { get; init; }
    public required bool Truncated { get; init; }
    [Description("start_line to continue a cut read")]
    public int? NextLine { get; init; }
    [Description("absent when not UTF-8 text or not stored")]
    public string? Content { get; init; }
    [Description("size of a file above the size limit")]
    public long? OmittedBytes { get; init; }
}

/// <summary>list_tree: a page of a directory's entries, subdirectories before files, each by path.</summary>
public sealed record ListTreeResult
{
    public required string Ref { get; init; }
    public required string Repository { get; init; }
    public string? Revision { get; init; }
    [Description("empty for the root")]
    public required string Path { get; init; }
    public required TreeStatus Status { get; init; }
    public required IReadOnlyList<string> Causes { get; init; }
    public required IReadOnlyList<TreeEntry> Entries { get; init; }
    public string? Continuation { get; init; }
}

/// <summary>A directory entry by its path from the repository root, with its size in bytes when it is a file.</summary>
public sealed record TreeEntry
{
    public required string Path { get; init; }
    public required bool Directory { get; init; }
    public long? Size { get; init; }
}

/// <summary>Whether a tree page lists every entry it covers.</summary>
public enum TreeStatus { Complete, Partial }
