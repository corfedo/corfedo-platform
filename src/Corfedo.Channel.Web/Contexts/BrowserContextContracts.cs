using System.Text.Json.Serialization;

namespace Corfedo.Channel.Web;

// Browser views of the saved context contracts. Context revisions and repository IDs are decimal strings.

[JsonConverter(typeof(JsonStringEnumConverter<BrowserContextOwner>))]
public enum BrowserContextOwner { Personal, Workspace }

/// <summary>
/// A usable context. Counts cover repositories the caller can read; <c>InaccessibleCount</c> is given only to a caller who may manage it.
/// </summary>
public sealed record BrowserContextSummary
{
    public required Guid ContextId { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required BrowserContextOwner Owner { get; init; }
    public required string Revision { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset ChangedAt { get; init; }
    public required int RepositoryCount { get; init; }
    public int? InaccessibleCount { get; init; }
    public required bool Manageable { get; init; }
}
public sealed record BrowserContextList
{
    public required IReadOnlyList<BrowserContextSummary> Contexts { get; init; }
}
public sealed record BrowserContextRepository
{
    public required string RepositoryId { get; init; }
    public required string Name { get; init; }
    public required string Provider { get; init; }
    public required string ForgeHost { get; init; }
    public required BrowserRepositoryStatus Status { get; init; }
}
/// <summary>A context with its repositories the caller can read, in name order.</summary>
public sealed record BrowserContext
{
    public required BrowserContextSummary Context { get; init; }
    public required IReadOnlyList<BrowserContextRepository> Repositories { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserContextCreate
{
    public required string Name { get; init; }
    public string? Description { get; init; }
    public required BrowserContextOwner Owner { get; init; }
    public required IReadOnlyList<string> RepositoryIds { get; init; }
}
/// <summary>A change at the context's revision. A null name or description keeps it; an empty description removes it.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserContextChange
{
    public required string Revision { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
    public IReadOnlyList<string> Add { get; init; } = [];
    public IReadOnlyList<string> Remove { get; init; } = [];
    public bool RemoveInaccessible { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserContextDelete
{
    public required string Revision { get; init; }
}
