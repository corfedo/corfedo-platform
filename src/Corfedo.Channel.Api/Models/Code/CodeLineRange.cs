namespace Corfedo.Channel.Api;

// One-based inclusive lines; an empty range has End = Start - 1.
public sealed record CodeLineRange
{
    public required uint Start { get; init; }
    public required uint End { get; init; }
}
