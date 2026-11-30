namespace Corfedo.Channel.Api;

public sealed record RepositoryPage
{
    public required IReadOnlyList<Repository> Repositories { get; init; }
    public string? NextCursor { get; init; }
}
// Name is canonical; Revision is the serving build's commit when one exists, and CommittedAt its committer date.
public sealed record Repository
{
    public required string RepositoryId { get; init; }
    public required string Name { get; init; }
    public string? Revision { get; init; }
    public DateTimeOffset? CommittedAt { get; init; }
}
