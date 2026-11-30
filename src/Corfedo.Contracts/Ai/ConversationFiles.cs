using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Ai;

/// <summary>
/// The files of one of the actor's conversations, read-only: every path in path order with all its versions, newest first, and the run and
/// message whose answer wrote each version.
/// </summary>
[Operation("ai.conversations.files.list", PlatformRole.AiApi)]
[Expose(PlatformRole.Web)]
[RequiresTenant(TenantPermissions.ConversationsRead)]
[MessagePackObject]
public sealed record ListAiConversationFilesRequest : IOperation<ListAiConversationFilesResponse>
{
    [Key(0)] public required Guid ConversationId { get; init; }

    public void Validate()
    {
        if (ConversationId == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A file listing names its conversation.");
    }
}

[MessagePackObject]
public sealed record ListAiConversationFilesResponse
{
    [Key(0)] public required IReadOnlyList<AiConversationFile> Files { get; init; }
}

[MessagePackObject]
public sealed record AiConversationFile
{
    [Key(0)] public required string Path { get; init; }
    /// <summary>Newest first; the first is the current version.</summary>
    [Key(1)] public required IReadOnlyList<AiConversationFileVersion> Versions { get; init; }
}

[MessagePackObject]
public sealed record AiConversationFileVersion
{
    [Key(0)] public required int Version { get; init; }
    [Key(1)] public required string MediaType { get; init; }
    [Key(2)] public required long Size { get; init; }
    [Key(3)] public required int LineCount { get; init; }
    [Key(4)] public required DateTimeOffset WrittenAt { get; init; }
    /// <summary>The run that wrote the version and the ordinal of its message; null for a version no run wrote.</summary>
    [Key(5)] public Guid? RunId { get; init; }
    [Key(6)] public int? MessageOrdinal { get; init; }
}

/// <summary>
/// The content of a version of a file of one of the actor's conversations, in chunks of at most <see cref="ChunkBytes"/>; the first chunk
/// carries the media type and size. A version holds up to 8 MiB, the most one operation message carries, so it travels in parts.
/// </summary>
[Operation("ai.conversations.files.read", PlatformRole.AiApi)]
[Expose(PlatformRole.Web, PlatformRole.Mcp)]
[RequiresTenant(TenantPermissions.ConversationsRead)]
[MessagePackObject]
public sealed record ReadAiConversationFileRequest : IStreamOperation<ReadAiConversationFileItem>
{
    public const int ChunkBytes = 1 << 20, MaximumPathLength = 1024;

    [Key(0)] public required Guid ConversationId { get; init; }
    [Key(1)] public required string Path { get; init; }
    [Key(2)] public required int Version { get; init; }

    public void Validate()
    {
        if (ConversationId == Guid.Empty || Path is null || Path.Length is 0 or > MaximumPathLength || Version < 1)
            throw new OperationFailure(FailureCode.InvalidArgument, "A file read names its conversation, a path of 1–1024 characters and a version.");
    }
}

[MessagePackObject]
public sealed record ReadAiConversationFileItem
{
    [Key(0)] public required byte[] Data { get; init; }
    /// <summary>Set on the first chunk.</summary>
    [Key(1)] public string? MediaType { get; init; }
    [Key(2)] public long? Size { get; init; }
}
