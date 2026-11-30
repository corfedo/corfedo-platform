namespace Corfedo.Channel.Api;

public sealed record CodeByteRange
{
    public required string Start { get; init; }
    public required string End { get; init; }
}
