namespace Corfedo.Channel.Api;

public sealed record CodeChunkResult
{
    public required CodeReadStatus Status { get; init; }
    public required string Repository { get; init; }
    public required string Path { get; init; }
    public string? Revision { get; init; }
    public string? CurrentRevision { get; init; }
    public IReadOnlyList<CodeSourceChunk> Chunks { get; init; } = [];
    public bool Truncated { get; init; }
    public CodeSearchExecution? Execution { get; init; }
}
