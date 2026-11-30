namespace Corfedo.Channel.Api;

// Who a saved context belongs to: the caller, or the workspace, whose contexts every member can use.
public enum ContextOwner { Personal, Workspace }

// A saved context the caller can use. Counts cover repositories the caller can read; inaccessibleCount counts the other repositories and is
// given only to a caller who may manage the context.
public sealed record SavedContext
{
    public required Guid ContextId { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required ContextOwner Owner { get; init; }
    public required string Revision { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset ChangedAt { get; init; }
    public required int RepositoryCount { get; init; }
    public int? InaccessibleCount { get; init; }
    public required bool Manageable { get; init; }
}

// The caller's contexts, then the workspace's, each by name.
public sealed record SavedContextList
{
    public required IReadOnlyList<SavedContext> Contexts { get; init; }
}

// Whether search can use the repository now; every value but Searchable says why not.
public enum ContextRepositoryStatus { Searchable, Unavailable, Indexing, Failed, NotIndexed }

public sealed record ContextRepository
{
    public required string RepositoryId { get; init; }
    // The canonical name.
    public required string Name { get; init; }
    public required string Provider { get; init; }
    public required string ForgeHost { get; init; }
    public required ContextRepositoryStatus Status { get; init; }
}

// A context with its repositories the caller can read, by name.
public sealed record SavedContextDetail
{
    public required SavedContext Context { get; init; }
    public required IReadOnlyList<ContextRepository> Repositories { get; init; }
}

// A new context of the caller or of the workspace. Repositories are selected by ID or name; each must be one the caller can read.
public sealed record CreateSavedContext
{
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required ContextOwner Owner { get; init; }
    public IReadOnlyList<RepositorySelector>? Repositories { get; init; }
}

// A change at the context's current revision. An absent name or description keeps it; an empty description removes it. Added repositories
// must be ones the caller can read; removeInaccessible removes every repository the caller can no longer read.
public sealed record ChangeSavedContext
{
    public required string Revision { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
    public IReadOnlyList<RepositorySelector>? Add { get; init; }
    public IReadOnlyList<RepositorySelector>? Remove { get; init; }
    public bool? RemoveInaccessible { get; init; }
}
