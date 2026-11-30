using Corfedo.Contracts.Execution;

namespace Corfedo.Contracts.Repositories;

/// <summary>The parts of a repository's catalogue entry a change touched.</summary>
[Flags]
public enum RepositoryCatalogueChanges
{
    None = 0,
    /// <summary>The repository entered the catalogue.</summary>
    Added = 1,
    Name = 2,
    Indexing = 4,
    Lifecycle = 8,
    Visibility = 16,
    Archived = 32,
    Fork = 64,
    /// <summary>The repository's presence on its forge (<c>GoneSince</c>).</summary>
    Presence = 128
}

/// <summary>
/// A repository's catalogue entry changed, committed with the change. Consumers read the entry's current state; <see cref="Changes"/> lets
/// them skip changes they do not depend on.
/// </summary>
[Message("catalog.repository_catalogue_changed")]
public sealed record RepositoryCatalogueChanged : IEvent
{
    public required Guid TenantId { get; init; }
    public required long RepositoryId { get; init; }
    public required RepositoryCatalogueChanges Changes { get; init; }
}
