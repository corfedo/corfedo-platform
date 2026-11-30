namespace Corfedo.Channel.Api;

// Lines and Bytes are mutually exclusive; without either the read starts at line 1.
public sealed record ReadCodeFile
{
    public required string Repository { get; init; }
    public required string Path { get; init; }
    public string? Revision { get; init; }
    public CodeLineSelection? Lines { get; init; }
    public CodeByteRange? Bytes { get; init; }
    public int? MaximumBytes { get; init; }
    public int? DeadlineMilliseconds { get; init; }
}
