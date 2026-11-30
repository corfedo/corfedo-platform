namespace Corfedo.Channel.Api;

public sealed record DependencyPage
{
    // The canonical repository name.
    public required string Repository { get; init; }
    // The commit of the build the rows describe.
    public string? Revision { get; init; }
    public required DependencyCoverageState State { get; init; }
    // Why the analysis failed.
    public string? Error { get; init; }
    // What in the repository can hide a use.
    public required IReadOnlyList<DependencyGapCount> Gaps { get; init; }
    // Present with security read.
    public RepositorySecurityState? SecurityState { get; init; }
    public required IReadOnlyList<Dependency> Dependencies { get; init; }
    public string? NextCursor { get; init; }
}

// One package version and kind of use (origin and directness) with its uses by file. Version is the installed version, the declared
// requirement or the action reference.
public sealed record Dependency
{
    public required DependencyEcosystem Ecosystem { get; init; }
    public required string Name { get; init; }
    public required string CanonicalName { get; init; }
    public required PackageOrigin Origin { get; init; }
    public required string Version { get; init; }
    public DependencyReferenceKind? ReferenceKind { get; init; }
    public required DependencyDirectness Directness { get; init; }
    public DependencyKind? Kind { get; init; }
    // The files with uses, in path order. With vulnerable, only the uses with unresolved findings.
    public required IReadOnlyList<DependencyFile> Files { get; init; }
    // Present with security read; the findings of all its uses.
    public DependencySecurity? Security { get; init; }
}

// A manifest or lockfile and the uses in it.
public sealed record DependencyFile
{
    public required string Path { get; init; }
    public required DependencyFileKind Kind { get; init; }
    // Why the uses are declared; present exactly for a Declared dependency.
    public DeclaredReason? DeclaredReason { get; init; }
    public required IReadOnlyList<DependencyUse> Uses { get; init; }
}

public sealed record DependencyUse
{
    // Where in the file the use is, such as a line or an installed path.
    public string? Location { get; init; }
    // The contexts of its file the use is limited to: lockfile target frameworks or configurations of an installed package, the
    // workflow job of an action, the Dockerfile stage of an image. Empty when the use is in every context of its file.
    public required IReadOnlyList<string> Contexts { get; init; }
    // What a declared or action use's declaration states beyond its constraint; null for an installed use.
    public DeclarationSpecification? Specification { get; init; }
}

// What a declaration states beyond its written constraint: its strength, the constraint another file supplies when the
// declaration's own is empty or a property, and the condition the file states for it as written (never evaluated).
public sealed record DeclarationSpecification
{
    public DependencyStrength? Strength { get; init; }
    public DeclarationSupplied? Supplied { get; init; }
    public string? Condition { get; init; }
}

public sealed record DeclarationSupplied
{
    public required string Value { get; init; }
    public required string Path { get; init; }
    public string? Property { get; init; }
}

// Unresolved findings, and whether advisories are matched against the dependency or why not. A dependency that is not checked
// has no findings and is never clean.
public sealed record DependencySecurity
{
    public required AdvisoryCheck Check { get; init; }
    public required int OpenFindings { get; init; }
    public required int UncertainFindings { get; init; }
    public SecuritySeverity? Severity { get; init; }
    // Advisory groups that affect some but not every version a declared range admits. A range with neither findings nor partial
    // overlaps is clear of every advisory.
    public required int PartialOverlaps { get; init; }
}
