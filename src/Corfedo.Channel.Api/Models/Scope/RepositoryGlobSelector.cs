namespace Corfedo.Channel.Api;

public sealed record RepositoryGlobSelector : RepositorySelector
{
    public required string Pattern { get; init; }
    public string? Provider { get; init; }
    public string? ForgeOrigin { get; init; }
}
