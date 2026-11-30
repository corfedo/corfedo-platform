using Corfedo.Contracts.Execution;
namespace Corfedo.Contracts.Indexing;

/// <summary>A new build of a repository was requested: it is the repository's desired build and supersedes any pending or running one.</summary>
[Message("indexing.build_requested")]
public sealed record IndexBuildRequested : IEvent
{
    public required Guid TenantId { get; init; }
    public required long RepositoryId { get; init; }
    public required Guid BuildId { get; init; }
}
