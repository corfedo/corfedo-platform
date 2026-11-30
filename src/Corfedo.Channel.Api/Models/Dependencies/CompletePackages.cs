namespace Corfedo.Channel.Api;

// Package names in use in the caller's repositories by name prefix, an ecosystem's most used packages with Ecosystem alone, or with
// Ecosystem and Name that package's versions by VersionPrefix.
public sealed record CompletePackages
{
    public DependencyEcosystem? Ecosystem { get; init; }
    public string? Prefix { get; init; }
    public string? Name { get; init; }
    public string? VersionPrefix { get; init; }
    public int Limit { get; init; } = 10;
}

public sealed record PackageCompletions
{
    public required IReadOnlyList<PackageCompletion> Packages { get; init; }
    public required bool HasMore { get; init; }
    // The coverage the names come from, with the gaps of the requested ecosystem or of every ecosystem.
    public required DependencyCoverage Coverage { get; init; }
}

// A package, or one of its versions when Version is set. Repositories counts the repositories declaring it, for an ecosystem's most used
// packages.
public sealed record PackageCompletion
{
    public required DependencyEcosystem Ecosystem { get; init; }
    public required string Name { get; init; }
    public required string CanonicalName { get; init; }
    public string? Version { get; init; }
    public int? Repositories { get; init; }
}
