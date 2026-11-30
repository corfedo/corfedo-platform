namespace Corfedo.Channel.Api;

// Highlights are half-open UTF-8 byte ranges relative to Content.
public sealed record CodeSourceChunk
{
    public required CodeByteRange Bytes { get; init; }
    public required CodeLineRange Lines { get; init; }
    public required string Content { get; init; }
    public IReadOnlyList<CodeByteRange> Highlights { get; init; } = [];
}
