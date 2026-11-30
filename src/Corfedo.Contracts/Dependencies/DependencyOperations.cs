using Corfedo.Contracts.Authorization;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Dependencies;

public enum DependencyEcosystem
{
    Npm, Cargo, Pypi, Maven, Nuget, Go, Rubygems, Packagist, Pub, Hex, Hackage, Swift, Vcpkg, Conan, Docker, Gradle, Terraform,
    GithubActions, Pulumi
}
// Versions: a file that states versions for other files' declarations and declares no dependencies.
public enum DependencyFileKind { Manifest, Lockfile, Checksums, Versions }
public enum DependencyFileOutcome { Parsed, Oversized, Malformed, NotUtf8, UnsupportedFormat, Excluded, BudgetExceeded }
public enum DependencyKind { Runtime, Dev, Build, Peer, Optional }
public enum DependencyResolution { LockfilePath, LockfileName, LockfileEntry }
public enum DependencySourceKind { Registry, Git, Oci, Url, Local }
public enum DependencyReferenceKind { Version, Range, Symbolic, Commit, Digest, Location }
// What a recorded hash covers and how it was computed; different kinds are never comparable.
public enum DependencyHashKind
{
    NpmIntegrity, YarnTarballSha1, YarnCacheChecksum, CargoCrate, NugetContent, PythonDistribution, ComposerDist, PubArchive,
    HexInner, HexOuter, GemFile, StackCabalFile, StackPantryTree, GoModuleH1, GoModH1, TerraformH1, TerraformZip
}
public enum DependencyHashAlgorithm { Sha1, Sha256, Sha384, Sha512 }
// How firmly a version or range declaration binds the resolver: Strict, the resolver picks inside the set; Minimum, a lower
// bound it may exceed; Preferred, a request dependency mediation may replace.
public enum DependencyStrength { Strict, Minimum, Preferred }
// Why a constraint is not classified: nothing written or supplied, an undefined property or catalog alias, a version managed
// outside the checkout, or a form the engine does not classify.
public enum DependencyGapKind { Empty, UnresolvedProperty, CatalogAlias, ManagedOutsideCheckout, UnsupportedForm }
public enum DependencyCoverageState { NotIndexed, Disabled, Pending, Failed, Partial, Scanned }
// What in an analysed build can hide a package use: files not parsed, and manifests of an ecosystem with a lockfile format that no
// lockfile owns (none at or above them, or one above that does not name them), whose transitive uses are not recorded.
public enum DependencyCoverageGap { FilesNotParsed, ManifestsWithoutLockfile, OwnershipNotEstablished }
// Whether advisories are matched against a dependency row, or why not. Checked: matched by its version, tag or range. The
// others name what the row lacks: an ecosystem or registry advisories cover, a release version (a git or URL source, a commit
// or digest pin, a branch or other name, no version), a version known without more resolution (a property the repository does
// not define, a version catalog alias, a version managed outside the checkout, a requirement its lockfile does not record), or a
// constraint form that is not evaluated (a range no lockfile resolves, an unclassified form).
public enum AdvisoryCheck
{
    Checked, UnsupportedEcosystem, OtherRegistry, GitOrUrlSource, CommitOrDigestPin, SymbolicReference, NoVersion, DeclaredRange,
    UnresolvedVersionProperty, CatalogAlias, ManagedOutsideCheckout, NotRecordedByLockfile, UnclassifiedConstraint
}
// Installed: lockfile packages. Declared: requirements a manifest's own project states.
public enum DependencyPopulation { Installed, Declared }
public enum DependencyReferenceClass
{
    Commit, Digest, ExactVersionWithRecordedHash, ExactVersion, LocationWithRecordedHash, Location, Movable, Local, Unclassified
}

/// <summary>
/// The coverage that limits a dependency answer over the caller's repositories: the repositories analysed (an applied dependency
/// projection of the serving build), those not analysed by state, which are not known to use or not use anything, and the gaps of
/// the analysed builds that can hide a use.
/// </summary>
[MessagePackObject]
public sealed record DependencyCoverage
{
    [Key(0)] public required long Analysed { get; init; }
    [Key(1)] public required IReadOnlyList<DependencyStateCount> NotAnalysed { get; init; }
    [Key(2)] public required IReadOnlyList<DependencyCoverageGapCount> Gaps { get; init; }
    // Ecosystems of the answer without a lockfile format whose packages have transitive dependencies: none of those are recorded.
    [Key(3)] public required IReadOnlyList<DependencyEcosystem> TransitiveNotRecorded { get; init; }
}

/// <summary>One gap kind of one ecosystem: its files and the analysed repositories that have it.</summary>
[MessagePackObject]
public sealed record DependencyCoverageGapCount
{
    [Key(0)] public required DependencyEcosystem Ecosystem { get; init; }
    [Key(1)] public required DependencyCoverageGap Kind { get; init; }
    [Key(2)] public required long Files { get; init; }
    [Key(3)] public required long Repositories { get; init; }
}

/// <summary>Dependency coverage of a repository's serving build, with its reference classes and recorded hash counts.</summary>
[Operation("dependencies.coverage.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepository(RepositoryPermissions.DependenciesRead)]
[MessagePackObject]
public sealed record GetDependencyCoverageRequest : IOperation<GetDependencyCoverageResponse>
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [RepositoryTarget]
    [Key(0)] public required long RepositoryId { get; init; }
    public void Validate()
    {
        if (RepositoryId <= 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "A positive repository ID is required.");
    }
}

[MessagePackObject]
public sealed record GetDependencyCoverageResponse
{
    [Key(0)] public required DependencyCoverageState State { get; init; }
    // The serving build the coverage describes; null when the repository has none.
    [Key(1)] public Guid? BuildId { get; init; }
    // The error code of a failed projection.
    [Key(2)] public string? Error { get; init; }
    [Key(3)] public IReadOnlyList<DependencyEcosystem> Ecosystems { get; init; } = [];
    // Files whose outcome is not parsed; they make coverage partial.
    [Key(4)] public IReadOnlyList<DependencyFileIssue> Issues { get; init; } = [];
    // Row counts, not distinct packages. A population's external classified rows exclude Local and Unclassified.
    [Key(5)] public IReadOnlyList<DependencyReferenceClassCount> ReferenceClasses { get; init; } = [];
    // Hashes the files state, per kind. Recorded evidence; nothing verifies them.
    [Key(6)] public IReadOnlyList<DependencyHashKindCount> RecordedHashes { get; init; } = [];
    // Checksum-file rows (go.sum) that no declared requirement links.
    [Key(7)] public long UnlinkedChecksumRows { get; init; }
}

[MessagePackObject]
public sealed record DependencyFileIssue
{
    [Key(0)] public required string Path { get; init; }
    [Key(1)] public required DependencyFileOutcome Outcome { get; init; }
    [Key(2)] public string? Code { get; init; }
}

[MessagePackObject]
public sealed record DependencyReferenceClassCount
{
    [Key(0)] public required DependencyPopulation Population { get; init; }
    [Key(1)] public required DependencyEcosystem Ecosystem { get; init; }
    [Key(2)] public required DependencyReferenceClass Class { get; init; }
    [Key(3)] public required long Rows { get; init; }
}

[MessagePackObject]
public sealed record DependencyHashKindCount
{
    [Key(0)] public required DependencyHashKind Kind { get; init; }
    [Key(1)] public required long Rows { get; init; }
}

/// <summary>
/// One page of the serving build's dependency evidence. The first page omits <see cref="BuildId"/>; later pages pass the
/// build of the first page and fail with <c>conflict</c> once another build serves.
/// </summary>
public abstract record DependencyEvidencePageRequest
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [RepositoryTarget]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public Guid? BuildId { get; init; }
    [Key(2)] public int? AfterOrdinal { get; init; }
    [Key(3)] public int Limit { get; init; } = 100;
    public void Validate()
    {
        if (RepositoryId <= 0 || Limit is < 1 or > 500 || AfterOrdinal is < 0 || (AfterOrdinal is not null && BuildId is null))
            throw new OperationFailure(FailureCode.InvalidArgument, "Use a positive repository ID, a page limit of 1–500 and a cursor with its build.");
    }
}

[Operation("dependencies.files.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepository(RepositoryPermissions.DependenciesRead)]
[MessagePackObject]
public sealed record ListDependencyFilesRequest : DependencyEvidencePageRequest, IOperation<ListDependencyFilesResponse>;
[Operation("dependencies.packages.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepository(RepositoryPermissions.DependenciesRead)]
[MessagePackObject]
public sealed record ListDependencyPackagesRequest : DependencyEvidencePageRequest, IOperation<ListDependencyPackagesResponse>;
[Operation("dependencies.requirements.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepository(RepositoryPermissions.DependenciesRead)]
[MessagePackObject]
public sealed record ListDependencyRequirementsRequest : DependencyEvidencePageRequest, IOperation<ListDependencyRequirementsResponse>;

[MessagePackObject]
public sealed record ListDependencyFilesResponse
{
    [Key(0)] public required Guid BuildId { get; init; }
    [Key(1)] public required IReadOnlyList<DependencyFileRow> Files { get; init; }
    [Key(2)] public int? NextOrdinal { get; init; }
}

[MessagePackObject]
public sealed record ListDependencyPackagesResponse
{
    [Key(0)] public required Guid BuildId { get; init; }
    [Key(1)] public required IReadOnlyList<DependencyPackageRow> Packages { get; init; }
    [Key(2)] public int? NextOrdinal { get; init; }
}

[MessagePackObject]
public sealed record ListDependencyRequirementsResponse
{
    [Key(0)] public required Guid BuildId { get; init; }
    [Key(1)] public required IReadOnlyList<DependencyRequirementRow> Requirements { get; init; }
    [Key(2)] public int? NextOrdinal { get; init; }
}

[MessagePackObject]
public sealed record DependencyFileRow
{
    [Key(0)] public required int Ordinal { get; init; }
    [Key(1)] public required string Path { get; init; }
    [Key(2)] public required DependencyEcosystem Ecosystem { get; init; }
    [Key(3)] public required DependencyFileKind Kind { get; init; }
    [Key(4)] public required string Format { get; init; }
    [Key(5)] public required long Bytes { get; init; }
    [Key(6)] public required DependencyFileOutcome Outcome { get; init; }
    [Key(7)] public string? Code { get; init; }
}

/// <summary>Where a package or requirement comes from and what identifies its content, as its file states it.</summary>
[MessagePackObject]
public sealed record DependencyProvenance
{
    [Key(0)] public DependencySourceKind? SourceKind { get; init; }
    // The sanitized locator: credentials and queries are removed from URLs.
    [Key(1)] public string? Source { get; init; }
    [Key(2)] public DependencyReferenceKind? ReferenceKind { get; init; }
    [Key(3)] public string? Reference { get; init; }
}

/// <summary>A hash stated in <see cref="Path"/>. Recorded evidence; nothing verifies it.</summary>
[MessagePackObject]
public sealed record DependencyRecordedHash
{
    [Key(0)] public required string Path { get; init; }
    [Key(1)] public required DependencyHashKind Kind { get; init; }
    [Key(2)] public DependencyHashAlgorithm? Algorithm { get; init; }
    [Key(3)] public required string Value { get; init; }
}

[MessagePackObject]
public sealed record DependencyPackageRow
{
    [Key(0)] public required int Ordinal { get; init; }
    [Key(1)] public required string Path { get; init; }
    [Key(2)] public required DependencyEcosystem Ecosystem { get; init; }
    [Key(3)] public string? Namespace { get; init; }
    [Key(4)] public required string Name { get; init; }
    [Key(5)] public required string Version { get; init; }
    [Key(6)] public string? Location { get; init; }
    [Key(7)] public DependencyKind? Kind { get; init; }
    [Key(8)] public bool? IsDirect { get; init; }
    [Key(9)] public required DependencyProvenance Provenance { get; init; }
    [Key(10)] public required IReadOnlyList<DependencyRecordedHash> RecordedHashes { get; init; }
}

[MessagePackObject]
public sealed record DependencyRequirementRow
{
    [Key(0)] public required int Ordinal { get; init; }
    [Key(1)] public required string Path { get; init; }
    // The requiring package; null when the file's own project states the requirement.
    [Key(2)] public int? FromPackage { get; init; }
    [Key(3)] public required DependencyEcosystem Ecosystem { get; init; }
    [Key(4)] public string? Namespace { get; init; }
    [Key(5)] public required string Name { get; init; }
    [Key(6)] public required string Constraint { get; init; }
    [Key(7)] public DependencyKind? Kind { get; init; }
    // The package the lockfile resolves the requirement to; null means its path is unavailable.
    [Key(8)] public int? ResolvedPackage { get; init; }
    [Key(9)] public DependencyResolution? Resolution { get; init; }
    [Key(10)] public required DependencyProvenance Provenance { get; init; }
    // Hashes the requirement's own file states for it and, for a go.mod requirement, the rows of the go.sum beside it.
    [Key(11)] public required IReadOnlyList<DependencyRecordedHash> RecordedHashes { get; init; }
    [Key(12)] public required DependencySpecification Specification { get; init; }
}

/// <summary>
/// What a declaration states beyond its written constraint: its strength and named version, the constraint another file of the
/// checkout supplies, the condition the file states for it, or why its constraint is not classified.
/// </summary>
[MessagePackObject]
public sealed record DependencySpecification
{
    // Set for version and range kinds.
    [Key(0)] public DependencyStrength? Strength { get; init; }
    // The single version the declaration names: a one-version form's version or the lower bound a bare minimum names.
    [Key(1)] public string? Version { get; init; }
    [Key(2)] public DependencySupplied? Supplied { get; init; }
    // The condition as written when the file makes the declaration conditional (an MSBuild condition, a Maven profile id, a
    // PEP 508 marker); it is never evaluated. Null when the file states none.
    [Key(3)] public string? Condition { get; init; }
    // Set exactly when the constraint is not classified.
    [Key(4)] public DependencyGap? Gap { get; init; }
}

/// <summary>
/// The constraint another file of the checkout supplies when a declaration's own is empty or a property reference, with
/// properties substituted; <see cref="Property"/> is set when the declaration names exactly one.
/// </summary>
[MessagePackObject]
public sealed record DependencySupplied
{
    [Key(0)] public required string Value { get; init; }
    [Key(1)] public required string Path { get; init; }
    [Key(2)] public string? Property { get; init; }
}

[MessagePackObject]
public sealed record DependencyGap
{
    [Key(0)] public required DependencyGapKind Kind { get; init; }
    // The property, argument or variable an unresolved property names, or the placeholder of an unsupported form.
    [Key(1)] public string? Detail { get; init; }
}
