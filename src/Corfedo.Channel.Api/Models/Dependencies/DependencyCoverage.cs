namespace Corfedo.Channel.Api;

// What in an analysed build can hide a package use: files not parsed, and manifests of an ecosystem with a lockfile format that no
// lockfile owns or names, whose transitive uses are not recorded.
public enum DependencyCoverageGap { FilesNotParsed, ManifestsWithoutLockfile, OwnershipNotEstablished }

// The coverage that limits a dependency answer over the caller's repositories. A repository not analysed is not known to use or not
// use anything, and the gaps of analysed repositories can hide a use, so no recorded use does not mean no use.
public sealed record DependencyCoverage
{
    public required int Analysed { get; init; }
    public required IReadOnlyList<DependencyStateCount> NotAnalysed { get; init; }
    public required IReadOnlyList<DependencyGapCount> Gaps { get; init; }
    // Ecosystems without a lockfile format whose packages have transitive dependencies: none of those are recorded.
    public required IReadOnlyList<DependencyEcosystem> TransitiveNotRecorded { get; init; }
}

public sealed record DependencyStateCount
{
    public required DependencyCoverageState State { get; init; }
    public required int Repositories { get; init; }
}

// One gap kind of one ecosystem: its files and the repositories that have it.
public sealed record DependencyGapCount
{
    public required DependencyEcosystem Ecosystem { get; init; }
    public required DependencyCoverageGap Kind { get; init; }
    public required int Files { get; init; }
    public required int Repositories { get; init; }
}
