namespace Corfedo.Channel.Api;

public sealed record CodeSearchCoverageTotals
{
    public int Total { get; init; }
    public int Complete { get; init; }
    public int Partial { get; init; }
    public int Unavailable { get; init; }
}
