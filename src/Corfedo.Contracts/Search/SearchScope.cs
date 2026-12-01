using System.Text.Json.Serialization;
using MessagePack;

namespace Corfedo.Contracts.Search;

[MessagePackObject]
public sealed record SearchScope
{
    // Omit both include lists for all authorized repositories. Explicit lists union with query qualifiers; an empty combined include set denies.
    [Key(0)] public IReadOnlyList<RepositorySelector>? Repositories { get; init; }
    [Key(1)] public IReadOnlyList<Guid>? ContextIds { get; init; }
    [Key(2)] public IReadOnlyList<RepositorySelector> ExcludedRepositories { get; init; } = [];
    [Key(3)] public RepositoryDirectoryScope? Directory { get; init; }
}

[MessagePackObject]
public sealed record RepositoryDirectoryScope
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required string Prefix { get; init; }
}

// The resolved scope as callers see it: how many repositories it selects and which inputs it ignored, never the repository lists,
// which grow with the tenant. Results and coverage name the repositories a page involves; the repository listing pages the rest.
[MessagePackObject]
public sealed record ResolvedSearchScope
{
    [Key(0)] public int IncludedCount { get; init; }
    [Key(1)] public int ExcludedCount { get; init; }
    [Key(2)] public IReadOnlyList<IgnoredScopeEntry> Ignored { get; init; } = [];
    [Key(3)] public IReadOnlyList<ScopeExclusion> Exclusions { get; init; } = [];
    // The saved contexts the scope used, selected by ID or by name.
    [Key(4)] public IReadOnlyList<ResolvedScopeContext> Contexts { get; init; } = [];
    // The repositories each kind of qualifier left out, by reason, each counted once per kind and reason: one that several depends_on:
    // qualifiers could not decide, as in a union of them, appears in several Exclusions entries but once here.
    [Key(5)] public IReadOnlyList<ScopeExclusionTotal> ExclusionTotals { get; init; } = [];
}

[MessagePackObject]
public sealed record ScopeExclusionTotal
{
    // depends_on or affected_by.
    [Key(0)] public required string Qualifier { get; init; }
    [Key(1)] public required int Repositories { get; init; }
    [Key(2)] public required ScopeExclusionReason Reason { get; init; }
}

[MessagePackObject]
public sealed record ResolvedScopeContext
{
    [Key(0)] public required Guid ContextId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required Corfedo.Contracts.Repositories.SavedContextOwner Owner { get; init; }
}

// NotAnalysed: the build search reads has no applied dependency projection (depends_on:) or no current vulnerability evaluation
// (affected_by:). Uncertain: the evidence cannot decide the version constraint or whether the advisory affects the repository.
// NoAccess: the caller lacks DependenciesRead (depends_on:) or SecurityRead (affected_by:) on the repository.
public enum ScopeExclusionReason { NotAnalysed, Uncertain, NoAccess }
/// <summary>
/// Repositories a depends_on: or affected_by: qualifier could not decide, by reason. They are left out of the scope whether the
/// qualifier is positive or negated, so a scope never claims a repository uses a package or is affected by an advisory without evidence.
/// </summary>
[MessagePackObject]
public sealed record ScopeExclusion
{
    // depends_on or affected_by.
    [Key(0)] public required string Qualifier { get; init; }
    // The qualifier value as written: ecosystem/package with an optional @constraint, or the advisory ID.
    [Key(1)] public required string Value { get; init; }
    [Key(2)] public bool Negated { get; init; }
    [Key(3)] public required ScopeExclusionReason Reason { get; init; }
    [Key(4)] public required int Repositories { get; init; }
    // The first MaximumNamed of them in catalogue order; the search page's repository table names them.
    [Key(5)] public IReadOnlyList<long> RepositoryIds { get; init; } = [];
    public const int MaximumNamed = 20;
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(IgnoredRepositorySelection), "repository")]
[JsonDerivedType(typeof(IgnoredContextSelection), "context")]
[JsonDerivedType(typeof(IgnoredOrganizationSelection), "organization")]
[Union(0, typeof(IgnoredRepositorySelection))]
[Union(1, typeof(IgnoredContextSelection))]
[Union(2, typeof(IgnoredOrganizationSelection))]
public abstract record IgnoredScopeEntry;
[MessagePackObject]
public sealed record IgnoredRepositorySelection : IgnoredScopeEntry
{
    [Key(0)] public required RepositorySelector Selector { get; init; }
    [Key(1)] public bool Excluded { get; init; }
}
[MessagePackObject]
public sealed record IgnoredContextSelection : IgnoredScopeEntry
{
    // Echo only the caller's input. Unknown and inaccessible context input has the same outcome.
    [Key(0)] public Guid? ContextId { get; init; }
    [Key(1)] public string? Name { get; init; }
    // A -context: filter; saved contexts selected by ID are always included.
    [Key(2)] public bool Excluded { get; init; }
}
// An org: filter that names the owner of no repository the caller can read.
[MessagePackObject]
public sealed record IgnoredOrganizationSelection : IgnoredScopeEntry
{
    [Key(0)] public required string Namespace { get; init; }
    [Key(1)] public bool Excluded { get; init; }
}
