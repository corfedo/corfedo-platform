using Corfedo.Contracts.Execution;
namespace Corfedo.Contracts.Indexing;

[Message("indexing.build_accepted")]
public sealed record IndexBuildAccepted : IEvent
{
    public required Guid TenantId { get; init; }
    public required long RepositoryId { get; init; }
    public required Guid BuildId { get; init; }
}
