namespace Corfedo.Channel.Api;

public sealed record RepositoryDirectoryScope
{
    public required string RepositoryId { get; init; }
    public required string Prefix { get; init; }
}
