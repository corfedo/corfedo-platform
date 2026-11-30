namespace Corfedo.Channel.Api;

public sealed record CodeFileResult
{
    public required CodeReadStatus Status { get; init; }
    public required string Repository { get; init; }
    public required string Path { get; init; }
    public string? Revision { get; init; }
    public string? CurrentRevision { get; init; }
    public string? Language { get; init; }
    public byte[] Content { get; init; } = [];
    public CodeByteRange? Bytes { get; init; }
    public CodeLineRange? Lines { get; init; }
    public uint LineCount { get; init; }
    public string FileSizeBytes { get; init; } = "0";
    public bool Truncated { get; init; }
    public bool LastLinePartial { get; init; }
    public bool ContentOmitted { get; init; }
}
