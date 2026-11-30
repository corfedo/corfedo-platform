namespace Corfedo.Channel.Api;

public sealed record ListCodeSymbols
{
    public required string Repository { get; init; }
    public required string Path { get; init; }
    public string? Revision { get; init; }
    public int? PageSize { get; init; }
    public int? DeadlineMilliseconds { get; init; }
    public string? MaximumWorkUnits { get; init; }
    public string? Continuation { get; init; }
}
