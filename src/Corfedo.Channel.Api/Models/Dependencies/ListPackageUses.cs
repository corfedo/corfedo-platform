namespace Corfedo.Channel.Api;

// Which repositories use one package, or one version of it with Origin and Version, and where; Revision is the usage revision the pages
// keep to. Limit counts uses.
public sealed record ListPackageUses
{
    public required DependencyEcosystem Ecosystem { get; init; }
    public required string Name { get; init; }
    public PackageOrigin? Origin { get; init; }
    public string? Version { get; init; }
    public string? Revision { get; init; }
    public string? Cursor { get; init; }
    public int Limit { get; init; } = 50;
}

public sealed record PackageUsePage
{
    // In repository name order, then origin, version and directness.
    public required IReadOnlyList<PackageUse> Uses { get; init; }
    // The number of uses.
    public required int Total { get; init; }
    public required string Revision { get; init; }
    public string? NextCursor { get; init; }
}

// One repository's use of one package version and kind of use (origin and directness), with its files at the commit of the repository's
// build. Version is the installed version, the declared requirement or the action reference.
public sealed record PackageUse
{
    public required string Repository { get; init; }
    public string? Commit { get; init; }
    public required string Version { get; init; }
    public required PackageOrigin Origin { get; init; }
    public required DependencyDirectness Directness { get; init; }
    public DependencyKind? Kind { get; init; }
    // The files with uses, in path order.
    public required IReadOnlyList<PackageUseFile> Files { get; init; }
}

// A manifest or lockfile, the uses in it, and the package's unresolved findings in it that the caller may read.
public sealed record PackageUseFile
{
    public required string Path { get; init; }
    public required DependencyFileKind Kind { get; init; }
    // Why the uses are declared; present exactly for a Declared use.
    public DeclaredReason? DeclaredReason { get; init; }
    public required IReadOnlyList<DependencyUse> Uses { get; init; }
    public IReadOnlyList<PackageUseFinding> Findings { get; init; } = [];
    // Advisory groups that affect some but not every version the file's declared range admits; zero without SecurityRead.
    public int PartialOverlaps { get; init; }
}

public sealed record PackageUseFinding
{
    public required string FindingId { get; init; }
    public required SecurityFindingState State { get; init; }
    public required string AdvisoryId { get; init; }
}
