using System.Text.Json.Serialization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Search;

// Stale: the requested revision is neither the serving nor the retained build's commit; the result carries CurrentRevision.
public enum CodeReadStatus { Found = 1, NotFound, Stale, Unavailable }
[Operation("search.files.read", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api, PlatformRole.Mcp, PlatformRole.AiExecutor, PlatformRole.AiScripts)]
[RequiresRepositories(RepositoryPermissions.CodeRead)]
[ReadAdmitted]
[MessagePackObject]
public sealed record ReadCodeFileRequest : IOperation<ReadCodeFileResponse>
{
    [Key(0)] public required CodeFileAddress File { get; init; }
    // Lines and Bytes are mutually exclusive; without either the read starts at line 1. MaximumBytes bounds the read: a line
    // or open read then ends after the last complete line that fits, and a byte read returns exactly the bounded bytes.
    [Key(1)] public CodeLineSelection? Lines { get; init; }
    [Key(2)] public CodeByteRange? Bytes { get; init; }
    // ReadFile is bounded by bytes and the shared deadline; its engine contract has no work-unit budget or execution summary.
    [Key(3)] public int? MaximumBytes { get; init; }
    [Key(4)] public int? DeadlineMilliseconds { get; init; }
}
[MessagePackObject]
public sealed record ReadCodeFileResponse
{
    [Key(0)] public required CodeReadStatus Status { get; init; }
    [Key(1)] public required string Repository { get; init; }
    [Key(2)] public required string Path { get; init; }
    // The resolved full commit SHA; CurrentRevision is the serving commit when Status is Stale.
    [Key(3)] public string? Revision { get; init; }
    [Key(4)] public string? CurrentRevision { get; init; }
    [Key(5)] public string? Language { get; init; }
    [Key(6)] public byte[] Content { get; init; } = [];
    [Key(7)] public CodeByteRange? Bytes { get; init; }
    // The returned range's lines; an empty range has End = Start - 1. Set only when found.
    [Key(8)] public CodeLineRange? Lines { get; init; }
    // Lines in the file, counting a final line without a line break; an empty file has none.
    [Key(9)] public uint LineCount { get; init; }
    [Key(10)] public ulong FileSizeBytes { get; init; }
    [Key(11)] public bool Truncated { get; init; }
    // The returned range ends inside a line, before the file end.
    [Key(12)] public bool LastLinePartial { get; init; }
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(13)] public required long RepositoryId { get; init; }
    // The file is above the build's file limit and its content is not stored: Content is empty and FileSizeBytes is its size.
    [Key(14)] public bool ContentOmitted { get; init; }
}

[Operation("search.symbols.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api)]
[RequiresRepositories(RepositoryPermissions.CodeRead)]
[ReadAdmitted]
[MessagePackObject]
public sealed record ListCodeSymbolsRequest : IOperation<ListCodeSymbolsResponse>
{
    [Key(0)] public required CodeFileAddress File { get; init; }
    // The effective page size (default 100, ceiling 1000) is part of continuation intent; budgets apply afresh to each page.
    [Key(1)] public int? PageSize { get; init; }
    [Key(2)] public int? DeadlineMilliseconds { get; init; }
    [Key(3)] public ulong? MaximumWorkUnits { get; init; }
    [Key(4)] public string? Continuation { get; init; }
}
// Id and ParentId are file-local and valid only within one response's revision.
[MessagePackObject]
public sealed record CodeSymbol
{
    [Key(0)] public required uint Id { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required CodeSymbolKind Kind { get; init; }
    [Key(3)] public required CodeByteRange Bytes { get; init; }
    [Key(4)] public required CodeLineRange Lines { get; init; }
    [Key(5)] public uint? ParentId { get; init; }
}
[MessagePackObject]
public sealed record ListCodeSymbolsResponse
{
    [Key(0)] public required CodeReadStatus Status { get; init; }
    [Key(1)] public required string Repository { get; init; }
    [Key(2)] public required string Path { get; init; }
    [Key(3)] public string? Revision { get; init; }
    [Key(4)] public string? CurrentRevision { get; init; }
    [Key(5)] public IReadOnlyList<CodeSymbol> Symbols { get; init; } = [];
    // A partial execution without a continuation does not establish that the file has no remaining symbols.
    [Key(6)] public CodeSearchExecution? Execution { get; init; }
    [Key(7)] public string? Continuation { get; init; }
}

[Operation("search.tree.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api, PlatformRole.Mcp, PlatformRole.AiExecutor, PlatformRole.AiScripts)]
[RequiresRepositories(RepositoryPermissions.CodeRead)]
[ReadAdmitted]
[MessagePackObject]
public sealed record ListCodeTreeRequest : IOperation<ListCodeTreeResponse>
{
    [Key(0)] public required CodeRepositoryAddress Repository { get; init; }
    // Empty selects the repository root; otherwise this is an exact relative directory, without a trailing slash.
    [Key(1)] public string Directory { get; init; } = "";
    [Key(2)] public int? PageSize { get; init; }
    [Key(3)] public int? DeadlineMilliseconds { get; init; }
    [Key(4)] public ulong? MaximumWorkUnits { get; init; }
    [Key(5)] public string? Continuation { get; init; }
}
[MessagePackObject]
public sealed record CodeTreeEntry
{
    [Key(0)] public required string Path { get; init; }
    [Key(1)] public required bool Directory { get; init; }
    [Key(2)] public ulong SizeBytes { get; init; }
}
[MessagePackObject]
public sealed record ListCodeTreeResponse
{
    [Key(0)] public required CodeReadStatus Status { get; init; }
    [Key(1)] public required string Repository { get; init; }
    [Key(2)] public string? Revision { get; init; }
    [Key(3)] public string? CurrentRevision { get; init; }
    // Subdirectories before files, each in UTF-8 byte order of the path.
    [Key(4)] public IReadOnlyList<CodeTreeEntry> Entries { get; init; } = [];
    [Key(5)] public CodeSearchExecution? Execution { get; init; }
    [Key(6)] public string? Continuation { get; init; }
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(7)] public required long RepositoryId { get; init; }
}

[Operation("search.chunks.read", PlatformRole.Gateway)]
[Expose(PlatformRole.Api)]
[RequiresRepositories(RepositoryPermissions.CodeRead)]
[ReadAdmitted]
[MessagePackObject]
public sealed record ReadCodeChunksRequest : IOperation<ReadCodeChunksResponse>
{
    [Key(0)] public required CodeFileAddress File { get; init; }
    // Up to 1000 half-open UTF-8 byte spans. Empty requests the first source window; the engine merges overlapping context windows.
    [Key(1)] public IReadOnlyList<CodeByteRange> Spans { get; init; } = [];
    // Defaults are 2 context lines, 10 chunks and 16 KiB total source bytes; ceilings are 1000, 100 and 1 MiB respectively.
    [Key(2)] public int? ContextLines { get; init; }
    [Key(3)] public int? MaximumChunks { get; init; }
    [Key(4)] public int? MaximumBytes { get; init; }
    [Key(5)] public int? DeadlineMilliseconds { get; init; }
    [Key(6)] public ulong? MaximumWorkUnits { get; init; }
}
[MessagePackObject]
public sealed record CodeSourceChunk
{
    [Key(0)] public required CodeByteRange Bytes { get; init; }
    [Key(1)] public required CodeLineRange Lines { get; init; }
    [Key(2)] public required string Content { get; init; }
    // Half-open UTF-8 byte ranges relative to Content, not the file.
    [Key(3)] public IReadOnlyList<CodeByteRange> Highlights { get; init; } = [];
    // The chunk starts after the start of its first line, or ends before the end of its last line: a match line too long for the
    // excerpt budget is cut around its match.
    [Key(4)] public bool CutBefore { get; init; }
    [Key(5)] public bool CutAfter { get; init; }
}
[MessagePackObject]
public sealed record ReadCodeChunksResponse
{
    [Key(0)] public required CodeReadStatus Status { get; init; }
    [Key(1)] public required string Repository { get; init; }
    [Key(2)] public required string Path { get; init; }
    [Key(3)] public string? Revision { get; init; }
    [Key(4)] public string? CurrentRevision { get; init; }
    [Key(5)] public IReadOnlyList<CodeSourceChunk> Chunks { get; init; } = [];
    [Key(6)] public bool Truncated { get; init; }
    [Key(7)] public CodeSearchExecution? Execution { get; init; }
}
