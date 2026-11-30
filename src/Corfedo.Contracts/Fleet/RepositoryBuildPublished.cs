using Corfedo.Contracts.Execution;
namespace Corfedo.Contracts.Fleet;

/// <summary>A repository's build became its serving build.</summary>
[Message("serving.repository_build_published")]
public sealed record RepositoryBuildPublished : IEvent
{
    public required Guid TenantId { get; init; }
    public required long RepositoryId { get; init; }
    public required Guid BuildId { get; init; }
}
