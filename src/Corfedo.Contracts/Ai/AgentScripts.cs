using System.Text;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Ai;

/// <summary>
/// Runs an agent's script for its run_script tool call, run-bound with the authority of that call. The script calls the catalog tools in
/// <see cref="Tools"/> through Gateway with the same authority; <see cref="DirectTools"/> are the run's other tools, which a script may only
/// name to learn that they are called directly. <see cref="Files"/> are the file operations of the run, which the script role performs on the
/// conversation's files itself. The response is the text the model receives without the refs it contained, the items those refs named and
/// where each ref stood, so the executor inserts citation keys without reading the text, followed by the items whose refs went into files the
/// script wrote. Only the AI executor invokes it; the script role cannot invoke it itself.
/// </summary>
[Operation("ai.scripts.run", PlatformRole.AiScripts)]
[Expose(PlatformRole.AiExecutor)]
[RequiresTenant(TenantPermissions.None)]
[MessagePackObject]
public sealed record RunAgentScriptRequest : IOperation<RunAgentScriptResponse>
{
    public const int MaximumCodeBytes = 64 * 1024, MaximumTools = 64, MaximumToolNameLength = 64;

    [Key(0)] public required string Code { get; init; }
    [Key(1)] public required IReadOnlyList<string> Tools { get; init; }
    [Key(2)] public IReadOnlyList<string> DirectTools { get; init; } = [];
    [Key(3)] public AgentScriptFiles Files { get; init; }

    public void Validate()
    {
        if (Code is null || Tools is null || DirectTools is null || Tools.Count + DirectTools.Count > MaximumTools
            || Tools.Concat(DirectTools).Any(x => x is null || x.Length is 0 or > MaximumToolNameLength))
            throw new OperationFailure(FailureCode.InvalidArgument, "A script names at most 64 tools of 1–64 characters.");
        if (!Enum.IsDefined(Files))
            throw new OperationFailure(FailureCode.InvalidArgument, "The file access of a script is none, read or write.");
        if (Encoding.UTF8.GetByteCount(Code) > MaximumCodeBytes)
            throw new OperationFailure(FailureCode.InvalidArgument, "A script has at most 64 KiB of code.");
    }
}

/// <summary>What a script may do with the conversation's files: nothing, list and read them, or also write them.</summary>
public enum AgentScriptFiles { None = 0, Read = 1, Write = 2 }

[MessagePackObject]
public sealed record RunAgentScriptResponse
{
    // The result, console output and call summary, or the failure JSON when ErrorCode is set.
    [Key(0)] public required string Content { get; init; }
    [Key(1)] public string? ErrorCode { get; init; }
    // The items whose refs the script's output contained, each once, in order of first appearance, then those only the files it wrote
    // contained.
    [Key(2)] public required IReadOnlyList<AgentScriptItem> Items { get; init; }
    // Tool calls the script made.
    [Key(3)] public required int Calls { get; init; }
    // Where each ref stood in Content, in ascending order.
    [Key(4)] public IReadOnlyList<AgentScriptCitation> Citations { get; init; } = [];
}

/// <summary>A ref removed from a script's content: the UTF-16 offset in the content where it stood and the index of its item.</summary>
[MessagePackObject]
public sealed record AgentScriptCitation
{
    [Key(0)] public required int Offset { get; init; }
    [Key(1)] public required int Item { get; init; }
}

public enum AgentScriptItemKind { Repository = 0, Source = 1, Directory = 2, Advisory = 3, Finding = 4 }

/// <summary>A thing a script returned by its ref: a repository, a file or directory at a revision, an advisory or a finding, and the lines it showed.</summary>
[MessagePackObject]
public sealed record AgentScriptItem
{
    [Key(0)] public required AgentScriptItemKind Kind { get; init; }
    [Key(1)] public long? RepositoryId { get; init; }
    [Key(2)] public string? Repository { get; init; }
    [Key(3)] public string? Revision { get; init; }
    [Key(4)] public string? Path { get; init; }
    [Key(5)] public string? Advisory { get; init; }
    [Key(6)] public long? FindingId { get; init; }
    [Key(7)] public int? LineCount { get; init; }
    [Key(8)] public IReadOnlyList<AgentScriptLines> Lines { get; init; } = [];
}

/// <summary>One-based inclusive lines.</summary>
[MessagePackObject]
public sealed record AgentScriptLines
{
    [Key(0)] public required int Start { get; init; }
    [Key(1)] public required int End { get; init; }
}
