namespace Corfedo.Channel.Api;

// Requested one-based inclusive lines; an omitted End reads to the file end, and an End past the file is the file end.
public sealed record CodeLineSelection
{
    public required uint Start { get; init; }
    public uint? End { get; init; }
}
