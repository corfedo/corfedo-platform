namespace Corfedo.Channel.Api;

public sealed record RepositoryIdSelector : RepositorySelector
{
    public required string RepositoryId { get; init; }
}
