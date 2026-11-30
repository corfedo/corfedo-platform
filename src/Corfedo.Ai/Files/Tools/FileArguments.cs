using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Corfedo.Data.Entities.Ai;

namespace Corfedo.Ai.Files.Tools;

// The arguments of the file tools, for direct calls and for files.* in scripts alike.

public sealed record FilesListArguments
{
    [Description("Only files whose path starts with this text, such as data/; every file when omitted."), StringLength(ConversationFiles.MaximumPathLength)]
    public string? Path { get; init; }
    [Description("The page to list, from 1; 1 when omitted."), Range(1, 10_000)]
    public int? Page { get; init; }
}

public sealed record FilesReadArguments
{
    [Description("The file path, such as notes.md or data/deps.csv."), StringLength(ConversationFiles.MaximumPathLength, MinimumLength = 1)]
    public required string Path { get; init; }
    [Description("The version to read; the current version when omitted."), Range(1, int.MaxValue)]
    public int? Version { get; init; }
    [Description("The first line to read."), Range(1, int.MaxValue)]
    public int? StartLine { get; init; }
    [Description("The last line to read."), Range(1, int.MaxValue)]
    public int? EndLine { get; init; }
}

public sealed record FilesWriteArguments
{
    [Description("The file path, such as notes.md or data/deps.csv; directories need no creating."), StringLength(ConversationFiles.MaximumPathLength, MinimumLength = 1)]
    public required string Path { get; init; }
    [Description("The text to write.")]
    public required string Content { get; init; }
    [Description("replace writes the content as the whole file; append adds it to the end of the version given. replace when omitted.")]
    public FileWriteMode? Mode { get; init; }
    [Description("The current version of the file, which this write is based on; omit it to create a new file."), Range(1, int.MaxValue)]
    public int? Version { get; init; }
    [Description("The media type, such as text/markdown or text/csv; from the extension when omitted, and kept from the version before."), StringLength(WorkspaceFile.MaximumMediaTypeLength)]
    public string? MediaType { get; init; }
}

public sealed record FilesEditArguments
{
    [Description("The file path."), StringLength(ConversationFiles.MaximumPathLength, MinimumLength = 1)]
    public required string Path { get; init; }
    [Description("The current version of the file, which the edits are based on."), Range(1, int.MaxValue)]
    public required int Version { get; init; }
    [Description("Replacements applied in order; all apply or none."), MinLength(1), MaxLength(100)]
    public required FileEditArgument[] Edits { get; init; }
}

public sealed record FileEditArgument
{
    [Description("Text the file contains exactly once, or at least once with replace_all.")]
    public required string Old { get; init; }
    [Description("The text that replaces it.")]
    public required string New { get; init; }
    [Description("Replace every occurrence of old.")]
    public bool? ReplaceAll { get; init; }
}

public sealed record ReturnArtifactArguments
{
    [Description("The path of the file to return, such as report.md."), StringLength(ConversationFiles.MaximumPathLength, MinimumLength = 1)]
    public required string Path { get; init; }
    [Description("The version to return; the current version when omitted."), Range(1, int.MaxValue)]
    public int? Version { get; init; }
    [Description("original returns the file as written.")]
    public required ArtifactFormat Format { get; init; }
    [Description("The artifact's name as the user sees it, such as Dependency report; the file name when omitted."), StringLength(AgentArtifact.MaximumNameLength, MinimumLength = 1)]
    public string? Name { get; init; }
}
