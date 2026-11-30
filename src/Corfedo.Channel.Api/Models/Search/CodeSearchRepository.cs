namespace Corfedo.Channel.Api;

// A repository the page names: in results, coverage and scope exclusions.
public sealed record CodeSearchRepository
{
    public required string RepositoryId { get; init; }
    // The canonical name.
    public required string Repository { get; init; }
    // Per depends_on: value the repository matched, the package versions behind the match.
    public IReadOnlyList<CodeSearchRepositoryDependency> Dependencies { get; init; } = [];
}
// The installed versions that matched, newest first, or, without an installed instance, the declared ranges.
public sealed record CodeSearchRepositoryDependency
{
    // The depends_on: value as written, as in the scope exclusions.
    public required string Value { get; init; }
    // The package name as the dependency evidence records it.
    public required string Package { get; init; }
    public IReadOnlyList<string> Installed { get; init; } = [];
    public IReadOnlyList<string> Declared { get; init; } = [];
}
