using System.Text.Json.Serialization;
using MessagePack;

namespace Corfedo.Contracts.Search;

// Null selectors mean the complete authorized set; an explicit empty set denies access.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(RepositoryIdSelector), "id")]
[JsonDerivedType(typeof(RepositoryNameSelector), "name")]
[JsonDerivedType(typeof(RepositoryGlobSelector), "glob")]
[JsonDerivedType(typeof(RepositoryRegexSelector), "regex")]
[Union(0, typeof(RepositoryIdSelector))]
[Union(1, typeof(RepositoryNameSelector))]
[Union(2, typeof(RepositoryGlobSelector))]
[Union(3, typeof(RepositoryRegexSelector))]
public abstract record RepositorySelector;

[MessagePackObject]
public sealed record RepositoryIdSelector : RepositorySelector
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long RepositoryId { get; init; }
}

[MessagePackObject]
public sealed record RepositoryNameSelector : RepositorySelector
{
    // Omit both to select every authorized forge match, never to guess one repository identity.
    [Key(0)] public string? Provider { get; init; }
    [Key(1)] public string? ForgeOrigin { get; init; }
    [Key(2)] public required string Name { get; init; }
}

[MessagePackObject]
public sealed record RepositoryGlobSelector : RepositorySelector
{
    [Key(0)] public required string Pattern { get; init; }
    // Omit both to match names across authorized forges; otherwise specify both.
    [Key(1)] public string? Provider { get; init; }
    [Key(2)] public string? ForgeOrigin { get; init; }
}

// An unanchored, case-insensitive regular expression over canonical repository names (forge host and path prefix, "/", name).
[MessagePackObject]
public sealed record RepositoryRegexSelector : RepositorySelector
{
    [Key(0)] public required string Pattern { get; init; }
}
