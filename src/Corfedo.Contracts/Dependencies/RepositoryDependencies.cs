using System.Text.Json.Serialization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Vulnerabilities;
using MessagePack;

namespace Corfedo.Contracts.Dependencies;

/// <summary>
/// The dependencies of a repository's serving build: one row per package, version and kind of use (origin and directness),
/// in package name order with a keyset cursor bound to the build. A row lists its uses, each installed instance and each root
/// requirement shown as declared or as an action reference, by file. With SecurityRead on the repository, rows carry the
/// open and uncertain findings of their uses and whether advisories were checked for them or why not, and the response carries the
/// repository's security analysis state. Filters apply to uses, so a row lists only the uses that match.
/// </summary>
[Operation("dependencies.repository.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api, PlatformRole.Mcp, PlatformRole.AiExecutor, PlatformRole.AiScripts)]
[RequiresRepository(RepositoryPermissions.DependenciesRead)]
[MessagePackObject]
public sealed record ListRepositoryDependenciesRequest : IOperation<ListRepositoryDependenciesResponse>
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [RepositoryTarget]
    [Key(0)] public required long RepositoryId { get; init; }
    // A substring of the package name, ignoring case.
    [Key(1)] public string? Query { get; init; }
    [Key(2)] public DependencyEcosystem? Ecosystem { get; init; }
    // Canonical package name; requires Ecosystem.
    [Key(3)] public string? Package { get; init; }
    // The exact installed version, declared constraint or action ref.
    [Key(4)] public string? Version { get; init; }
    [Key(5)] public DependencyDirectness? Directness { get; init; }
    // Only uses with open or uncertain findings; requires SecurityRead.
    [Key(6)] public bool Vulnerable { get; init; }
    [Key(7)] public string? Cursor { get; init; }
    // Rows per page.
    [Key(8)] public int Limit { get; init; } = 50;
    public void Validate()
    {
        if (RepositoryId <= 0 || (Ecosystem is { } ecosystem && !Enum.IsDefined(ecosystem)) || (Directness is { } directness && !Enum.IsDefined(directness))
            || Limit is < 1 or > 100 || Cursor is { Length: 0 or > 4096 })
            throw new OperationFailure(FailureCode.InvalidArgument, "Use a positive repository, known filter values, a page limit of 1–100 and a cursor from a previous page.");
        if (Query is not null && (Query.Length > 256 || Query.Trim().Length == 0))
            throw new OperationFailure(FailureCode.InvalidArgument, "A name filter has 1–256 characters, not counting surrounding spaces.");
        if (Package is not null && (Ecosystem is null || Package.Length is 0 or > 1024))
            throw new OperationFailure(FailureCode.InvalidArgument, "A package filter needs an ecosystem and a name of 1–1,024 characters.");
        if (Version is { Length: 0 or > 1024 })
            throw new OperationFailure(FailureCode.InvalidArgument, "A version filter has 1–1,024 characters.");
    }
}

[MessagePackObject]
public sealed record ListRepositoryDependenciesResponse
{
    // The dependency coverage of the serving build; only Scanned and Partial have rows.
    [Key(0)] public required DependencyCoverageState State { get; init; }
    [Key(1)] public Guid? BuildId { get; init; }
    // The repository's security analysis state; null without SecurityRead. Finding counts are current only when Scanned.
    [Key(2)] public RepositorySecurityState? SecurityState { get; init; }
    [Key(3)] public required IReadOnlyList<RepositoryDependencyRow> Rows { get; init; }
    [Key(4)] public string? NextCursor { get; init; }
    // The commit of the serving build, at which the rows' files are read.
    [Key(5)] public string? Commit { get; init; }
    // Whether the caller may read the repository's files.
    [Key(6)] public required bool CodeReadable { get; init; }
    // The error code of a failed projection.
    [Key(7)] public string? Error { get; init; }
    // The gaps of the serving build that can hide a use; Partial when files were not parsed.
    [Key(8)] public IReadOnlyList<DependencyCoverageGapCount> Gaps { get; init; } = [];
}

[MessagePackObject]
public sealed record RepositoryDependencyRow
{
    [Key(0)] public required DependencyEcosystem Ecosystem { get; init; }
    // The name as the file writes it.
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required string CanonicalName { get; init; }
    [Key(3)] public required PackageOrigin Origin { get; init; }
    // The installed version, the declared constraint (supplied by another file of the checkout when the declaration's own is
    // empty or a property) or the action ref.
    [Key(4)] public required string Text { get; init; }
    [Key(5)] public DependencyReferenceKind? ReferenceKind { get; init; }
    [Key(6)] public required DependencyDirectness Directness { get; init; }
    [Key(7)] public DependencyKind? Kind { get; init; }
    // Null without SecurityRead. Sums the findings of the uses, which share one advisory check.
    [Key(8)] public RepositoryDependencySecurity? Security { get; init; }
    // The files with uses, in path order.
    [Key(9)] public required IReadOnlyList<RepositoryDependencyFile> Files { get; init; }
}

[MessagePackObject]
public sealed record RepositoryDependencyFile
{
    // The lockfile or manifest.
    [Key(0)] public required string Path { get; init; }
    [Key(1)] public required DependencyFileKind Kind { get; init; }
    // In location and ordinal order.
    [Key(2)] public required IReadOnlyList<RepositoryDependencyUse> Uses { get; init; }
    // Why the file's uses are declared; set exactly for a declared row.
    [Key(3)] public DeclaredReason? DeclaredReason { get; init; }
}

[MessagePackObject]
public sealed record RepositoryDependencyUse
{
    // Where in the file the use is, such as a line or an installed path.
    [Key(0)] public string? Location { get; init; }
    // The package ordinal of an installed use, the requirement ordinal of a declared or action use.
    [Key(1)] public required int Ordinal { get; init; }
    // The contexts of its file the use is limited to, in ordinal order: an installed package's lockfile contexts (NuGet
    // target sections, Gradle configurations), or an action's workflow job and an image's Dockerfile stage. Empty when the
    // use is in every context of its file.
    [Key(2)] public required IReadOnlyList<string> Contexts { get; init; }
    // What a declared or action use's declaration states beyond its written constraint; null for an installed use.
    [Key(3)] public DependencySpecification? Specification { get; init; }
}

/// <summary>
/// The security status of an occurrence. An occurrence advisories are not checked for has no findings and is never clean;
/// its check names the reason.
/// </summary>
[MessagePackObject]
public sealed record RepositoryDependencySecurity
{
    [Key(0)] public required AdvisoryCheck Check { get; init; }
    [Key(1)] public required long OpenFindings { get; init; }
    [Key(2)] public required long UncertainFindings { get; init; }
    // The highest severity of the open and uncertain findings; null without any.
    [Key(3)] public SecuritySeverity? Severity { get; init; }
    // The subject findings of the occurrence carry (the findings version filter); null when not checked.
    [Key(4)] public string? Subject { get; init; }
    // Advisory groups that affect some but not every version a declared range admits; without findings the range allows
    // affected versions, with neither it is clear of every advisory.
    [Key(5)] public long PartialOverlaps { get; init; }
}
