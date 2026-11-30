namespace Corfedo.Channel.Api;

public sealed record SearchScope
{
    public IReadOnlyList<RepositorySelector>? Repositories { get; init; }
    public IReadOnlyList<Guid>? ContextIds { get; init; }
    public IReadOnlyList<RepositorySelector> ExcludedRepositories { get; init; } = [];
    public RepositoryDirectoryScope? Directory { get; init; }
}
