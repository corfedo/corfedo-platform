namespace Corfedo.Channel.Api;

public sealed record ScopeExclusionTotal
{
    public required string Qualifier { get; init; }
    public required ScopeExclusionReason Reason { get; init; }
    public required int Repositories { get; init; }
}
