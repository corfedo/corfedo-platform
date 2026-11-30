namespace Corfedo.Channel.Api;

public sealed record GetPackageUsage
{
    public required DependencyEcosystem Ecosystem { get; init; }
    public required string Name { get; init; }
}

// The versions of one package in use, with how many of the caller's analysed repositories use each. Revision pins later file pages.
public sealed record PackageUsage
{
    public required string CanonicalName { get; init; }
    public required IReadOnlyList<PackageUsageVersion> Versions { get; init; }
    public required int UsingRepositories { get; init; }
    // Using repositories that only declare the package, with no installed version: the version they use is not known.
    public required int DeclaredOnlyRepositories { get; init; }
    // The caller's repositories' coverage, with the gaps of the package's ecosystem.
    public required DependencyCoverage Coverage { get; init; }
    public required bool AdvisoriesSupported { get; init; }
    public required string Revision { get; init; }
}

public sealed record PackageUsageVersion
{
    public required PackageOrigin Origin { get; init; }
    public required string Version { get; init; }
    public required int Repositories { get; init; }
    public required int Direct { get; init; }
    public required int Transitive { get; init; }
    public required int Unknown { get; init; }
    public required int Instances { get; init; }
}
