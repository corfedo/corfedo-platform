using Corfedo.Ai.Prompts;
using Corfedo.Contracts.Ai;
using Microsoft.Extensions.AI;

namespace Corfedo.Ai.Files.Tools;

/// <summary>
/// The file tools of a conversation's working area as the model sees them. files_list and files_read are offered when the conversation has
/// files or the profile writes them; the profile's Files switch (<see cref="ProfileSwitch"/>) offers files_write, files_edit and
/// return_artifact. Their results are in <see cref="FileResults"/>.
/// </summary>
public static class FileTools
{
    public const string List = "files_list", Read = "files_read", Write = "files_write", Edit = "files_edit", ReturnArtifact = "return_artifact";

    /// <summary>The profile tool that offers the write tools.</summary>
    public const string ProfileSwitch = "files";

    public const int PageSize = 100;

    public static IReadOnlyList<string> Names { get; } = [List, Read, Write, Edit, ReturnArtifact];
    public static IReadOnlyList<string> ReadTools { get; } = [List, Read];

    internal static IEnumerable<AIFunctionDeclaration> Declarations { get; } =
    [
        ToolArguments.Declare<FilesListArguments>(List,
            "Lists the files of this conversation with their current version, lines and size, in path order, 100 per page."),
        ToolArguments.Declare<FilesReadArguments>(Read,
            "Reads a file of this conversation, the current version by default, with line numbers; at most 64 KiB per read."),
        ToolArguments.Declare<FilesWriteArguments>(Write,
            "Writes a file of this conversation as a new version. To create a file, omit version; to replace or append to a file, give the version you read. A write based on a version that is no longer current fails with stale_version and the current version. Cite evidence in a file with cite: links as in answers."),
        ToolArguments.Declare<FilesEditArguments>(Edit,
            "Edits a file of this conversation as a new version: each old text is replaced by its new text, all or none. Give the version you read; a version that is no longer current fails with stale_version."),
        ToolArguments.Declare<ReturnArtifactArguments>(ReturnArtifact,
            "Returns a file version of this conversation to the user as an artifact of this answer, shown as a card they can open and download. Write and review the file first. Return the files this answer delivers; a file returned in an earlier answer is not returned again unless this answer changed it."),
    ];

    /// <summary>What a run's scripts may do with the conversation's files: what its file tools do.</summary>
    public static AgentScriptFiles ScriptAccess(IEnumerable<string> tools)
    {
        var names = tools.ToHashSet(StringComparer.Ordinal);
        return names.Contains(Write) ? AgentScriptFiles.Write : names.Contains(Read) ? AgentScriptFiles.Read : AgentScriptFiles.None;
    }

    internal static FileEdit Replacement(FileEditArgument edit) => new() { Old = edit.Old, New = edit.New, ReplaceAll = edit.ReplaceAll == true };
}
