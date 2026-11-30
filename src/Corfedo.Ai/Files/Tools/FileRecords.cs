using System.ComponentModel;

namespace Corfedo.Ai.Files.Tools;

/// <summary>files.list: a page of the conversation's files in path order with their current versions.</summary>
public sealed record FilesListResult
{
    public required IReadOnlyList<FileEntryRecord> Files { get; init; }
    [Description("files under the path, on every page")]
    public required int Total { get; init; }
    public int? NextPage { get; init; }
}

/// <summary>A file by its current version.</summary>
public sealed record FileEntryRecord
{
    public required string Path { get; init; }
    public required int Version { get; init; }
    public required string MediaType { get; init; }
    public required int Lines { get; init; }
    [Description("bytes")]
    public required long Size { get; init; }
    public required DateTimeOffset WrittenAt { get; init; }
}

/// <summary>files.read: the lines of a version that were read and where a cut read continues.</summary>
public sealed record FilesReadResult
{
    public required string Path { get; init; }
    public required int Version { get; init; }
    public required string MediaType { get; init; }
    public int? StartLine { get; init; }
    public int? EndLine { get; init; }
    public required int LineCount { get; init; }
    public required bool Truncated { get; init; }
    [Description("startLine to continue a cut read")]
    public int? NextLine { get; init; }
    public required string Content { get; init; }
}

/// <summary>files.write and files.edit: the new version.</summary>
public sealed record FilesWriteResult
{
    public required string Path { get; init; }
    public required int Version { get; init; }
    public required int Lines { get; init; }
    [Description("bytes")]
    public required long Size { get; init; }
    [Description("edits only")]
    public int? Replacements { get; init; }
    [Description("cite: keys that name no evidence")]
    public required IReadOnlyList<string> Unresolved { get; init; }
}
