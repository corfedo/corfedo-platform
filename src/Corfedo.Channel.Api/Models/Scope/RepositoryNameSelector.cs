namespace Corfedo.Channel.Api;

public sealed record RepositoryNameSelector : RepositorySelector
{
    public string? Provider { get; init; }
    public string? ForgeOrigin { get; init; }
    public required string Name { get; init; }
}
