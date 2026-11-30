using Corfedo.Contracts.Repositories;
using Corfedo.Features.Search.Scope;

namespace Corfedo.Features.Search.State;

public sealed record RepositoryEntitlements
{
    public required IReadOnlyList<long> RepositoryIds { get; init; }
    public required IReadOnlyList<AuthorizedRepositoryName> Names { get; init; }
    // Whether the IDs are every active repository of the tenant, so a database read can filter by tenant instead of by ID.
    public bool Whole { get; init; }
    // The caller's personal contexts, then the workspace contexts.
    public IReadOnlyList<OwnedRepositoryContext> Contexts { get; init; } = [];
}

// Membership is selection input only; every repository still requires current read permission.
public sealed record OwnedRepositoryContext
{
    public required Guid ContextId { get; init; }
    public required string Name { get; init; }
    public required SavedContextOwner Owner { get; init; }
    public required long Revision { get; init; }
    public required IReadOnlyList<long> RepositoryIds { get; init; }
}
