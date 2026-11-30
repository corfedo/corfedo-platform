namespace Corfedo.Channel.Api;

public sealed record ReadCodeChunks
{
    public required string Repository { get; init; }
    public required string Path { get; init; }
    public string? Revision { get; init; }
    public IReadOnlyList<CodeByteRange> Spans { get; init; } = [];
    public int? ContextLines { get; init; }
    public int? MaximumChunks { get; init; }
    public int? MaximumBytes { get; init; }
    public int? DeadlineMilliseconds { get; init; }
    public string? MaximumWorkUnits { get; init; }
}
