namespace Corfedo.Channel.Api;

public sealed record ListPackageFindings
{
    public required DependencyEcosystem Ecosystem { get; init; }
    public required string Name { get; init; }
}

// One package's findings per matched version and state, with the advisories behind each version's unresolved findings.
public sealed record PackageFindings
{
    public required IReadOnlyList<PackageVersionFindings> Versions { get; init; }
}

public sealed record PackageVersionFindings
{
    public required SecurityFindingOrigin Origin { get; init; }
    public required string Version { get; init; }
    public required int Open { get; init; }
    public required int Uncertain { get; init; }
    public required int Dismissed { get; init; }
    public required int Resolved { get; init; }
    public required int Repositories { get; init; }
    public required IReadOnlyList<PackageVersionAdvisory> Advisories { get; init; }
}

public sealed record PackageVersionAdvisory
{
    public required SecurityAdvisoryHeading Advisory { get; init; }
    public required IReadOnlyList<string> FixedVersions { get; init; }
    public required int Open { get; init; }
}
