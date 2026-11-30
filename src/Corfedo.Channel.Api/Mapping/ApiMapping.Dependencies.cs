using Dep = Corfedo.Contracts.Dependencies;
using Vul = Corfedo.Contracts.Vulnerabilities;

namespace Corfedo.Channel.Api;

// Public dependency and security values share their names with the application's; requests name repositories, which the endpoints resolve.
internal static partial class ApiMapping
{
    public static TTo Enum<TTo>(System.Enum value) where TTo : struct, System.Enum => System.Enum.Parse<TTo>(value.ToString());
    public static TTo? Optional<TTo>(System.Enum? value) where TTo : struct, System.Enum => value is null ? null : Enum<TTo>(value);

    private static DependencyUse Use(Dep.RepositoryDependencyUse use) => new()
    {
        Location = use.Location, Contexts = use.Contexts, Specification = use.Specification is { } specification ? Specification(specification) : null
    };

    public static DeclarationSpecification Specification(Dep.DependencySpecification specification) => new()
    {
        Strength = Optional<DependencyStrength>(specification.Strength),
        Supplied = specification.Supplied is { } supplied ? new() { Value = supplied.Value, Path = supplied.Path, Property = supplied.Property } : null,
        Condition = specification.Condition
    };

    // Counts are 64-bit in the application and fit 32 bits in practice; an overflow fails instead of wrapping.
    public static int Count(long value) => checked((int)value);

    public static Dep.ListRepositoryDependenciesRequest ToApplication(ListDependencies value, long repositoryId) => new()
    {
        RepositoryId = repositoryId, Query = value.Query, Ecosystem = Optional<Dep.DependencyEcosystem>(value.Ecosystem), Package = value.Package,
        Version = value.Version, Directness = Optional<Dep.DependencyDirectness>(value.Directness), Vulnerable = value.Vulnerable, Cursor = value.Cursor,
        Limit = value.Limit
    };

    public static DependencyPage ToPublic(string repository, Dep.ListRepositoryDependenciesResponse value) => new()
    {
        Repository = repository, Revision = value.Commit, State = Enum<DependencyCoverageState>(value.State), Error = value.Error, Gaps = Gaps(value.Gaps),
        SecurityState = Optional<RepositorySecurityState>(value.SecurityState), NextCursor = value.NextCursor,
        Dependencies = [.. value.Rows.Select(row => new Dependency
        {
            Ecosystem = Enum<DependencyEcosystem>(row.Ecosystem), Name = row.Name, CanonicalName = row.CanonicalName, Origin = Enum<PackageOrigin>(row.Origin),
            Version = row.Text, ReferenceKind = Optional<DependencyReferenceKind>(row.ReferenceKind), Directness = Enum<DependencyDirectness>(row.Directness),
            Kind = Optional<DependencyKind>(row.Kind),
            Files = [.. row.Files.Select(file => new DependencyFile
            {
                Path = file.Path, Kind = Enum<DependencyFileKind>(file.Kind), DeclaredReason = Optional<DeclaredReason>(file.DeclaredReason),
                Uses = [.. file.Uses.Select(Use)]
            })],
            Security = row.Security is { } security ? new()
            {
                Check = Enum<AdvisoryCheck>(security.Check), OpenFindings = Count(security.OpenFindings), UncertainFindings = Count(security.UncertainFindings),
                Severity = Optional<SecuritySeverity>(security.Severity), PartialOverlaps = Count(security.PartialOverlaps)
            } : null
        })]
    };

    public static Dep.CompletePackagesRequest ToApplication(CompletePackages value) => new()
    {
        Ecosystem = Optional<Dep.DependencyEcosystem>(value.Ecosystem), Prefix = value.Prefix, Name = value.Name, VersionPrefix = value.VersionPrefix,
        Limit = value.Limit
    };

    public static PackageCompletions ToPublic(Dep.CompletePackagesResponse value) => new()
    {
        HasMore = value.HasMore, Coverage = Coverage(value.Coverage),
        Packages = [.. value.Suggestions.Select(x => new PackageCompletion
        {
            Ecosystem = Enum<DependencyEcosystem>(x.Ecosystem), Name = x.DisplayName, CanonicalName = x.CanonicalName, Version = x.Version,
            Repositories = x.Repositories is { } count ? Count(count) : null
        })]
    };

    private static DependencyCoverage Coverage(Dep.DependencyCoverage value) => new()
    {
        Analysed = Count(value.Analysed), Gaps = Gaps(value.Gaps), TransitiveNotRecorded = [.. value.TransitiveNotRecorded.Select(x => Enum<DependencyEcosystem>(x))],
        NotAnalysed = [.. value.NotAnalysed.Select(x => new DependencyStateCount { State = Enum<DependencyCoverageState>(x.State), Repositories = Count(x.Repositories) })]
    };

    private static IReadOnlyList<DependencyGapCount> Gaps(IReadOnlyList<Dep.DependencyCoverageGapCount> gaps) => [.. gaps.Select(x => new DependencyGapCount
    {
        Ecosystem = Enum<DependencyEcosystem>(x.Ecosystem), Kind = Enum<DependencyCoverageGap>(x.Kind), Files = Count(x.Files), Repositories = Count(x.Repositories)
    })];

    public static Dep.GetPackageUsageRequest ToApplication(GetPackageUsage value) => new()
    {
        Ecosystem = Enum<Dep.DependencyEcosystem>(value.Ecosystem), Name = value.Name
    };

    public static PackageUsage ToPublic(Dep.GetPackageUsageResponse value) => new()
    {
        CanonicalName = value.CanonicalName, UsingRepositories = Count(value.UsingRepositories), DeclaredOnlyRepositories = Count(value.DeclaredOnlyRepositories),
        Coverage = Coverage(value.Coverage),
        AdvisoriesSupported = value.AdvisoriesSupported, Revision = value.Revision,
        Versions = [.. value.Versions.Select(x => new PackageUsageVersion
        {
            Origin = Enum<PackageOrigin>(x.Origin), Version = x.Text, Repositories = Count(x.Repositories), Direct = Count(x.Direct),
            Transitive = Count(x.Transitive), Unknown = Count(x.Unknown), Instances = Count(x.Instances)
        })]
    };

    public static Dep.ListPackageRepositoriesRequest ToApplication(ListPackageUses value) => new()
    {
        Ecosystem = Enum<Dep.DependencyEcosystem>(value.Ecosystem), Name = value.Name, Origin = Optional<Dep.PackageOrigin>(value.Origin), Text = value.Version,
        Revision = value.Revision, Cursor = value.Cursor, Limit = value.Limit
    };

    public static PackageUsePage ToPublic(Dep.ListPackageRepositoriesResponse value) => new()
    {
        Total = Count(value.Total), Revision = value.Revision, NextCursor = value.NextCursor,
        Uses = [.. value.Rows.Select(x => new PackageUse
        {
            Repository = x.RepositoryName, Commit = x.Commit, Version = x.Text, Origin = Enum<PackageOrigin>(x.Origin),
            Directness = Enum<DependencyDirectness>(x.Directness), Kind = Optional<DependencyKind>(x.Kind),
            Files = [.. x.Files.Select(file => new PackageUseFile
            {
                Path = file.Path, Kind = Enum<DependencyFileKind>(file.Kind), DeclaredReason = Optional<DeclaredReason>(file.DeclaredReason),
                Uses = [.. file.Uses.Select(Use)],
                Findings = [.. file.Findings.Select(f => new PackageUseFinding
                {
                    FindingId = ApiNumbers.Format(f.FindingId), State = Enum<SecurityFindingState>(f.State), AdvisoryId = f.AdvisoryId
                })],
                PartialOverlaps = Count(file.PartialOverlaps)
            })]
        })]
    };

    public static Vul.GetPackageFindingsRequest ToApplication(ListPackageFindings value) => new()
    {
        Ecosystem = Enum<Dep.DependencyEcosystem>(value.Ecosystem), Name = value.Name
    };

    public static PackageFindings ToPublic(Vul.GetPackageFindingsResponse value) => new()
    {
        Versions = [.. value.Versions.Select(x => new PackageVersionFindings
        {
            Origin = Enum<SecurityFindingOrigin>(x.Origin), Version = x.Subject, Open = Count(x.Open), Uncertain = Count(x.Uncertain),
            Dismissed = Count(x.Dismissed), Resolved = Count(x.Resolved), Repositories = Count(x.Repositories),
            Advisories = [.. x.Advisories.Select(a => new PackageVersionAdvisory
            {
                Advisory = ToPublic(a.Advisory), FixedVersions = a.FixedVersions, Open = Count(a.Open)
            })]
        })]
    };
}
