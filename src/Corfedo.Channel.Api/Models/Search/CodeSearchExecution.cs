namespace Corfedo.Channel.Api;

public sealed record CodeSearchExecution
{
    public required string WorkUnits { get; init; }
    public IReadOnlyList<SearchPartialReason> PartialReasons { get; init; } = [];
}
