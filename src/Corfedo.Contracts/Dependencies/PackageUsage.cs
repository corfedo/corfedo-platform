using System.Text;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Vulnerabilities;
using MessagePack;

namespace Corfedo.Contracts.Dependencies;

// Installed: lockfile instances. Declared: a requirement no installed instance stands for (DeclaredReason says why). Action: a
// GitHub Actions reference.
public enum PackageOrigin { Installed, Declared, Action }
// Why a declared use has no installed version, by its file: no lockfile at or above its manifest (NoLockfile); a lockfile above it
// the manifest is not matched to (NotMatchedToLockfile); a lockfile covers it but records no version (NotResolved: an unresolved
// lockfile requirement, or a requirement of a covered manifest whose name no covering lockfile records); or the
// ecosystem has no lockfile format (NoLockfileFormat: Go, Maven, Vcpkg, Docker, Pulumi).
public enum DeclaredReason { NoLockfile, NotMatchedToLockfile, NotResolved, NoLockfileFormat }
// Direct: the instance is a lockfile root (a resolved root requirement or is_direct). Unknown is never shown as transitive.
public enum DependencyDirectness { Direct, Transitive, Unknown }
// Explore: filters and package pages. SearchScope: depends_on: and affected_by: values, which also need CodeRead.
public enum CompletionPurpose { Explore, SearchScope }

/// <summary>
/// A visible repository whose serving build has no applied dependency projection, counted by coverage state. Such a
/// repository is not known to use or not use a package.
/// </summary>
[MessagePackObject]
public sealed record DependencyStateCount
{
    [Key(0)] public required DependencyCoverageState State { get; init; }
    [Key(1)] public required long Repositories { get; init; }
}

/// <summary>
/// The versions of one package in use among the serving builds of repositories where the caller has DependenciesRead:
/// installed versions, declared constraints and action refs, each with its repository count split by strongest
/// directness. The name is canonicalized by the ecosystem's advisory naming rule; identity is exact.
/// </summary>
[Operation("dependencies.packages.usage", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api, PlatformRole.Mcp, PlatformRole.AiExecutor, PlatformRole.AiScripts)]
[RequiresRepositories(RepositoryPermissions.DependenciesRead)]
[MessagePackObject]
public sealed record GetPackageUsageRequest : IOperation<GetPackageUsageResponse>
{
    [Key(0)] public required DependencyEcosystem Ecosystem { get; init; }
    [Key(1)] public required string Name { get; init; }
    public void Validate() => PackageNames.Validate(Ecosystem, Name);
}

[MessagePackObject]
public sealed record GetPackageUsageResponse
{
    [Key(0)] public required string CanonicalName { get; init; }
    [Key(1)] public required IReadOnlyList<PackageUsageVersion> Versions { get; init; }
    // The visible repositories' coverage, with the gaps of the package's ecosystem.
    [Key(2)] public required DependencyCoverage Coverage { get; init; }
    // Whether vulnerability analysis evaluates advisories for the ecosystem; findings per version come from security.packages.findings.
    [Key(3)] public required bool AdvisoriesSupported { get; init; }
    // The visible repositories and serving builds the counts describe; repository pages carry it.
    [Key(4)] public required string Revision { get; init; }
    // Repositories using any version, each counted once.
    [Key(5)] public required long UsingRepositories { get; init; }
    // Using repositories where the caller also has SecurityRead, which finding counts cover.
    [Key(6)] public required long SecurityReadableRepositories { get; init; }
    // Using repositories that only declare the package, with no installed version: the version they use is not known.
    [Key(7)] public required long DeclaredOnlyRepositories { get; init; }
}

/// <summary>One version in use. A repository counts once, by its strongest evidence: direct, then transitive, then unknown.</summary>
[MessagePackObject]
public sealed record PackageUsageVersion
{
    [Key(0)] public required PackageOrigin Origin { get; init; }
    // The installed version as the lockfile records it, the declared constraint or the action ref.
    [Key(1)] public required string Text { get; init; }
    // The finding subject the row joins on: the installed version after the ecosystem's identity rule (a Gemfile.lock
    // platform suffix is removed), the version a declaration names, or the text itself.
    [Key(2)] public required string Subject { get; init; }
    [Key(3)] public required long Repositories { get; init; }
    [Key(4)] public required long Direct { get; init; }
    [Key(5)] public required long Transitive { get; init; }
    [Key(6)] public required long Unknown { get; init; }
    [Key(7)] public required long Instances { get; init; }
    // Null when a row states no source kind.
    [Key(8)] public required IReadOnlyList<DependencySourceKind?> SourceKinds { get; init; }
}

/// <summary>
/// Which repositories use a package, or one of its versions, and where: one row per repository, version and kind of use
/// (origin and directness) in a serving build of a repository where the caller has DependenciesRead, paged in repository
/// name order. Each row holds the files with uses in path order; files of repositories where the caller has SecurityRead
/// carry the package's unresolved findings in that file.
/// </summary>
[Operation("dependencies.packages.repositories", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api, PlatformRole.Mcp, PlatformRole.AiExecutor, PlatformRole.AiScripts)]
[RequiresRepositories(RepositoryPermissions.DependenciesRead)]
[MessagePackObject]
public sealed record ListPackageRepositoriesRequest : IOperation<ListPackageRepositoriesResponse>
{
    [Key(0)] public required DependencyEcosystem Ecosystem { get; init; }
    [Key(1)] public required string Name { get; init; }
    // One version: the usage row's origin and text (version, constraint or ref). Without them, every version.
    [Key(2)] public PackageOrigin? Origin { get; init; }
    [Key(3)] public string? Text { get; init; }
    // The usage revision the rows must belong to; the request fails with Conflict when it changed.
    [Key(4)] public string? Revision { get; init; }
    [Key(5)] public string? Cursor { get; init; }
    // The number of rows per page.
    [Key(6)] public int Limit { get; init; } = 50;
    public void Validate()
    {
        PackageNames.Validate(Ecosystem, Name);
        if ((Origin is { } origin && !Enum.IsDefined(origin)) || Origin is null != Text is null || Text is { Length: > 1024 } || Limit is < 1 or > 100
            || Cursor is { Length: 0 or > 4096 } || Revision is { Length: 0 or > 64 })
            throw new OperationFailure(FailureCode.InvalidArgument,
                "Use a known origin with a text of at most 1,024 characters or neither, a page limit of 1–100 and a cursor from a previous page.");
    }
}

[MessagePackObject]
public sealed record ListPackageRepositoriesResponse
{
    [Key(0)] public required IReadOnlyList<PackageRepositoryRow> Rows { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
    // The number of rows.
    [Key(2)] public required long Total { get; init; }
    [Key(3)] public required string Revision { get; init; }
}

/// <summary>One repository's use of one package version, with one origin and directness, in the files of its serving build.</summary>
[MessagePackObject]
public sealed record PackageRepositoryRow
{
    [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required string RepositoryName { get; init; }
    [Key(2)] public required Guid BuildId { get; init; }
    // The commit of the row's build, at which its files are read.
    [Key(3)] public string? Commit { get; init; }
    [Key(4)] public required PackageOrigin Origin { get; init; }
    // The installed version, declared constraint or action ref.
    [Key(5)] public required string Text { get; init; }
    [Key(6)] public required DependencyDirectness Directness { get; init; }
    // The kind of the first use.
    [Key(7)] public DependencyKind? Kind { get; init; }
    // The files with uses, in path order.
    [Key(8)] public required IReadOnlyList<PackageRepositoryFile> Files { get; init; }
}

[MessagePackObject]
public sealed record PackageRepositoryFile
{
    // The lockfile or manifest.
    [Key(0)] public required string Path { get; init; }
    [Key(1)] public required DependencyFileKind Kind { get; init; }
    // In location and ordinal order.
    [Key(2)] public required IReadOnlyList<RepositoryDependencyUse> Uses { get; init; }
    // Unresolved findings of the package in the file; empty without SecurityRead on the repository.
    [Key(3)] public required IReadOnlyList<PackageRowFinding> Findings { get; init; }
    // Why the file's uses are declared; set exactly for a declared row.
    [Key(4)] public DeclaredReason? DeclaredReason { get; init; }
    // Advisory groups that affect some but not every version the file's declared range admits; zero without SecurityRead.
    [Key(5)] public long PartialOverlaps { get; init; }
}

[MessagePackObject]
public sealed record PackageRowFinding
{
    [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long FindingId { get; init; }
    [Key(1)] public required SecurityFindingState State { get; init; }
    [Key(2)] public required string AdvisoryId { get; init; }
    [Key(3)] public required SecuritySeverity Severity { get; init; }
}

/// <summary>
/// Package name or version completion over the serving builds of permitted repositories: with Prefix, distinct (ecosystem,
/// canonical name) pairs installed or declared under the prefix, an exact match first; with an Ecosystem alone, its root
/// requirements declared by the most serving builds first; with Name and VersionPrefix, the installed versions of that
/// package, newest first by the ecosystem's comparer and unparsable versions after them in textual order. The SearchScope
/// purpose also requires CodeRead. Names in hidden repositories are never suggested.
/// </summary>
[Operation("dependencies.packages.complete", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api, PlatformRole.Mcp, PlatformRole.AiExecutor, PlatformRole.AiScripts)]
[RequiresRepositories(RepositoryPermissions.DependenciesRead)]
[MessagePackObject]
public sealed record CompletePackagesRequest : IOperation<CompletePackagesResponse>
{
    [Key(0)] public CompletionPurpose Purpose { get; init; }
    [Key(1)] public DependencyEcosystem? Ecosystem { get; init; }
    [Key(2)] public string? Prefix { get; init; }
    [Key(3)] public string? Name { get; init; }
    [Key(4)] public string? VersionPrefix { get; init; }
    [Key(5)] public int Limit { get; init; } = 10;
    public void Validate()
    {
        static bool Bytes(string? x, int min) => x is not null && Encoding.UTF8.GetByteCount(x) is var n && n >= min && n <= 120;
        var names = Prefix is not null ? Name is null && VersionPrefix is null && Bytes(Prefix, 1)
            : Name is not null ? Ecosystem is not null && Bytes(Name, 1) && Bytes(VersionPrefix, 0)
            : Ecosystem is not null && VersionPrefix is null;
        if (!Enum.IsDefined(Purpose) || (Ecosystem is { } e && !Enum.IsDefined(e)) || !names || Limit is < 1 or > 20)
            throw new OperationFailure(FailureCode.InvalidArgument,
                "Use a name prefix of 1–120 bytes, an ecosystem alone, or an ecosystem, a name and a version prefix of up to 120 bytes, and a limit of 1–20.");
    }
}

/// <summary>
/// The package that the most permitted repositories' serving builds declare as a root requirement, for the search page's
/// example query. GitHub Actions references are workflow steps rather than code dependencies and are not counted. Ties go to
/// the ecosystem, then the canonical name. Repositories need DependenciesRead and CodeRead, as for depends_on:.
/// </summary>
[Operation("dependencies.packages.most_used", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepositories(RepositoryPermissions.DependenciesRead)]
[MessagePackObject]
public sealed record GetMostUsedPackageRequest : IOperation<GetMostUsedPackageResponse>;

[MessagePackObject]
public sealed record GetMostUsedPackageResponse
{
    // Absent when no permitted repository has an applied dependency projection with a root requirement.
    [Key(0)] public PackageSuggestion? Package { get; init; }
    [Key(1)] public long Repositories { get; init; }
}

[MessagePackObject]
public sealed record CompletePackagesResponse
{
    [Key(0)] public required IReadOnlyList<PackageSuggestion> Suggestions { get; init; }
    [Key(1)] public required bool HasMore { get; init; }
    // The coverage the names come from, with the gaps of the requested ecosystem or of every ecosystem.
    [Key(2)] public required DependencyCoverage Coverage { get; init; }
}

[MessagePackObject]
public sealed record PackageSuggestion
{
    [Key(0)] public required DependencyEcosystem Ecosystem { get; init; }
    [Key(1)] public required string CanonicalName { get; init; }
    // A name as an evidence row records it.
    [Key(2)] public required string DisplayName { get; init; }
    [Key(3)] public string? Version { get; init; }
    // The qualifier value in the search grammar: ecosystem/name or ecosystem/name@version.
    [Key(4)] public required string Insertion { get; init; }
    // The serving builds that declare the package as a root requirement, for an ecosystem's most used packages.
    [Key(5)] public long? Repositories { get; init; }
    // The prefix is this package's name in its ecosystem's canonical form, though it may be written otherwise.
    [Key(6)] public bool Exact { get; init; }
}

public static class PackageNames
{
    /// <summary>The ecosystem's name in qualifier values and node identities, as the engine payload writes it.</summary>
    public static string Token(DependencyEcosystem ecosystem) =>
        ecosystem == DependencyEcosystem.GithubActions ? "github-actions" : ecosystem.ToString().ToLowerInvariant();

    public static void Validate(DependencyEcosystem ecosystem, string name)
    {
        if (!Enum.IsDefined(ecosystem) || name.Length is 0 or > 512)
            throw new OperationFailure(FailureCode.InvalidArgument, "A known ecosystem and a name of 1–512 characters are required.");
    }
}
