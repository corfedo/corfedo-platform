using System.Text.Json.Serialization;

namespace Corfedo.Channel.Web;

// Browser views of package usage, the package directory, package completion and a repository's dependency projects. Repository IDs
// are decimal strings; build IDs and the per-page not-analysed counts are omitted.

[JsonConverter(typeof(JsonStringEnumConverter<BrowserDependencyEcosystem>))]
public enum BrowserDependencyEcosystem
{
    Npm, Cargo, Pypi, Maven, Nuget, Go, Rubygems, Packagist, Pub, Hex, Hackage, Swift, Vcpkg, Conan, Docker, Gradle, Terraform,
    GithubActions, Pulumi
}
/// <summary>Installed: lockfile instances. Declared: a requirement no installed instance stands for. Action: a GitHub Actions reference.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserPackageOrigin>))]
public enum BrowserPackageOrigin { Installed, Declared, Action }
/// <summary>
/// Why a declared use has no installed version: no lockfile at or above its manifest, a lockfile above it the manifest is not
/// matched to, the covering lockfile records no version, or the ecosystem has no lockfile format.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserDeclaredReason>))]
public enum BrowserDeclaredReason { NoLockfile, NotMatchedToLockfile, NotResolved, NoLockfileFormat }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserDependencyDirectness>))]
public enum BrowserDependencyDirectness { Direct, Transitive, Unknown }
/// <summary>A group of the packages no direct package of a lockfile reaches: stated not direct without a recorded path, or not known.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserDependencyTreeGroup>))]
public enum BrowserDependencyTreeGroup { PathNotRecorded, DirectnessUnknown }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserDependencySourceKind>))]
public enum BrowserDependencySourceKind { Registry, Git, Oci, Url, Local }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserDependencyKind>))]
public enum BrowserDependencyKind { Runtime, Dev, Build, Peer, Optional }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserDependencyCoverageState>))]
public enum BrowserDependencyCoverageState { NotIndexed, Disabled, Pending, Failed, Partial, Scanned }
/// <summary>Version: one version. Range: several. Symbolic: a movable name. Commit and Digest: content-addressed. Location: a URL or path.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserDependencyReferenceKind>))]
public enum BrowserDependencyReferenceKind { Version, Range, Symbolic, Commit, Digest, Location }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserDependencyFileKind>))]
public enum BrowserDependencyFileKind { Manifest, Lockfile, Checksums, Versions }
/// <summary>Explore: the dependency explorer and package page. SearchScope: search qualifier values, which also need CodeRead.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserCompletionPurpose>))]
public enum BrowserCompletionPurpose { Explore, SearchScope }
/// <summary>Locked: a lockfile and the manifests it covers. Lockfile: a lockfile that covers no manifest. Manifest: a manifest no
/// lockfile covers. Workflows: the repository's GitHub Actions workflows.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserDependencyProjectKind>))]
public enum BrowserDependencyProjectKind { Locked, Lockfile, Manifest, Workflows }
/// <summary>Package: a lockfile instance. Requirement: a declaration, action reference or image.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserDependencyTreeRowKind>))]
public enum BrowserDependencyTreeRowKind { Package, Requirement }
/// <summary>Checked: matched against advisories. Otherwise why advisories are not matched against the row.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserAdvisoryCheck>))]
public enum BrowserAdvisoryCheck
{
    Checked, UnsupportedEcosystem, OtherRegistry, GitOrUrlSource, CommitOrDigestPin, SymbolicReference, NoVersion, DeclaredRange,
    UnresolvedVersionProperty, CatalogAlias, ManagedOutsideCheckout, NotRecordedByLockfile, UnclassifiedConstraint
}

/// <summary>Versions of one package in use among repositories where the caller has DependenciesRead.</summary>
public sealed record BrowserPackageUsage
{
    public required string CanonicalName { get; init; }
    public required IReadOnlyList<BrowserPackageUsageVersion> Versions { get; init; }
    public required bool AdvisoriesSupported { get; init; }
    /// <summary>The state the counts describe; Used by pages carry it.</summary>
    public required string Revision { get; init; }
    public required long UsingRepositories { get; init; }
    public required long AnalysedRepositories { get; init; }
    /// <summary>Using repositories where the caller also has SecurityRead, which finding counts cover.</summary>
    public required long SecurityReadableRepositories { get; init; }
}
/// <summary>One version in use; a repository counts once, by its strongest directness.</summary>
public sealed record BrowserPackageUsageVersion
{
    public required BrowserPackageOrigin Origin { get; init; }
    /// <summary>The installed version, declared constraint or action ref.</summary>
    public required string Text { get; init; }
    /// <summary>The finding subject the row joins on.</summary>
    public required string Subject { get; init; }
    public required long Repositories { get; init; }
    public required long Direct { get; init; }
    public required long Transitive { get; init; }
    public required long Unknown { get; init; }
    public required long Instances { get; init; }
    public required IReadOnlyList<BrowserDependencySourceKind?> SourceKinds { get; init; }
}
/// <summary>
/// A page of a repository's dependencies in its serving build, one row per package, version and kind of use. Only Scanned and Partial coverage have rows; the security
/// state and each row's security are present with SecurityRead.
/// </summary>
public sealed record BrowserRepositoryDependencyPage
{
    public required BrowserDependencyCoverageState State { get; init; }
    public BrowserSecurityState? SecurityState { get; init; }
    public required IReadOnlyList<BrowserRepositoryDependencyRow> Rows { get; init; }
    public string? NextCursor { get; init; }
    /// <summary>The commit of the serving build, at which the rows' files open.</summary>
    public string? Commit { get; init; }
    public required bool CodeReadable { get; init; }
}
public sealed record BrowserRepositoryDependencyRow
{
    public required BrowserDependencyEcosystem Ecosystem { get; init; }
    /// <summary>The name as the file writes it.</summary>
    public required string Name { get; init; }
    public required string CanonicalName { get; init; }
    public required BrowserPackageOrigin Origin { get; init; }
    /// <summary>The installed version, declared constraint or action ref.</summary>
    public required string Text { get; init; }
    public BrowserDependencyReferenceKind? ReferenceKind { get; init; }
    public required BrowserDependencyDirectness Directness { get; init; }
    public BrowserDependencyKind? Kind { get; init; }
    /// <summary>The findings of its uses.</summary>
    public BrowserRepositoryDependencySecurity? Security { get; init; }
    /// <summary>The files with uses, in path order.</summary>
    public required IReadOnlyList<BrowserRepositoryDependencyFile> Files { get; init; }
}
public sealed record BrowserRepositoryDependencyFile
{
    /// <summary>The lockfile or manifest.</summary>
    public required string Path { get; init; }
    public required BrowserDependencyFileKind Kind { get; init; }
    public required IReadOnlyList<BrowserRepositoryDependencyUse> Uses { get; init; }
    /// <summary>Why the file's uses are declared; set exactly for a declared row.</summary>
    public BrowserDeclaredReason? DeclaredReason { get; init; }
}
public sealed record BrowserRepositoryDependencyUse
{
    public string? Location { get; init; }
    public required int Ordinal { get; init; }
    /// <summary>The contexts of its file the use is limited to: lockfile target sections or configurations, a workflow job, a Dockerfile stage.</summary>
    public required IReadOnlyList<string> Contexts { get; init; }
    /// <summary>What a declared or action use's declaration states beyond its written constraint; null for an installed use.</summary>
    public BrowserDependencySpecification? Specification { get; init; }
}
/// <summary>Whether advisories are checked for the occurrence or why not, and its open and uncertain findings with their highest severity.</summary>
public sealed record BrowserRepositoryDependencySecurity
{
    public required BrowserAdvisoryCheck Check { get; init; }
    public required long OpenFindings { get; init; }
    public required long UncertainFindings { get; init; }
    public BrowserSecuritySeverity? Severity { get; init; }
    /// <summary>The subject the occurrence's findings carry, for the findings version filter; null when not checked.</summary>
    public string? Subject { get; init; }
    /// <summary>Advisory groups that affect some but not every version a declared range admits.</summary>
    public required long PartialOverlaps { get; init; }
}
public sealed record BrowserPackageCompletions
{
    public required IReadOnlyList<BrowserPackageSuggestion> Suggestions { get; init; }
    public required bool HasMore { get; init; }
}
/// <summary>The package most permitted repositories declare; absent without dependency analysis.</summary>
public sealed record BrowserMostUsedPackage
{
    public BrowserPackageSuggestion? Package { get; init; }
    public required long Repositories { get; init; }
}
public sealed record BrowserPackageSuggestion
{
    public required BrowserDependencyEcosystem Ecosystem { get; init; }
    public required string CanonicalName { get; init; }
    /// <summary>A name as an evidence row records it.</summary>
    public required string DisplayName { get; init; }
    public string? Version { get; init; }
    /// <summary>The search qualifier value: ecosystem/name or ecosystem/name@version.</summary>
    public required string Insertion { get; init; }
    /// <summary>The serving builds that declare the package as a root requirement, for an ecosystem's most used packages.</summary>
    public long? Repositories { get; init; }
}

/// <summary>
/// The dependency projects of a repository's serving build. Only Scanned and Partial coverage have projects; the security state and
/// finding counts are present with SecurityRead.
/// </summary>
public sealed record BrowserDependencyProjectPage
{
    public required BrowserDependencyCoverageState State { get; init; }
    public BrowserSecurityState? SecurityState { get; init; }
    /// <summary>The serving build the projects describe; tree, match and use reads conflict for another.</summary>
    public string? Revision { get; init; }
    public string? Commit { get; init; }
    public required bool CodeReadable { get; init; }
    public required IReadOnlyList<BrowserDependencyProject> Projects { get; init; }
    public string? NextCursor { get; init; }
    public required long Total { get; init; }
    /// <summary>Distinct packages (ecosystem and name) over every project, and with SecurityRead those with open or uncertain findings.</summary>
    public required long Packages { get; init; }
    public long? WithFindings { get; init; }
}
public sealed record BrowserDependencyProject
{
    public required BrowserDependencyProjectKind Kind { get; init; }
    /// <summary>The lockfile, or the manifest of a Manifest project; null for workflows.</summary>
    public string? Path { get; init; }
    public required BrowserDependencyEcosystem Ecosystem { get; init; }
    /// <summary>The package the project's manifest publishes, or its directory's last segment; empty at the repository root.</summary>
    public required string Name { get; init; }
    public required string Directory { get; init; }
    public required IReadOnlyList<BrowserDependencyProjectFile> Files { get; init; }
    public required long Direct { get; init; }
    public required long Total { get; init; }
    /// <summary>A lockfile's direct packages; with none, the top level lists every package and both groups are empty.</summary>
    public required long DirectPackages { get; init; }
    public required long PathNotRecorded { get; init; }
    public required long DirectnessUnknown { get; init; }
    /// <summary>Why a manifest project's declarations are declared; null for other kinds.</summary>
    public BrowserDeclaredReason? DeclaredReason { get; init; }
    public long? WithFindings { get; init; }
    public BrowserSecuritySeverity? Severity { get; init; }
}
public sealed record BrowserDependencyProjectFile
{
    public required string Path { get; init; }
    public required BrowserDependencyFileKind Kind { get; init; }
}
public sealed record BrowserDependencyTreePage
{
    public required IReadOnlyList<BrowserDependencyTreeRow> Rows { get; init; }
    public string? NextCursor { get; init; }
    public required long Total { get; init; }
}
public sealed record BrowserDependencyTreeRow
{
    public required BrowserDependencyTreeRowKind Kind { get; init; }
    public required BrowserDependencyEcosystem Ecosystem { get; init; }
    /// <summary>The package name as the file writes it.</summary>
    public required string Name { get; init; }
    public required string CanonicalName { get; init; }
    /// <summary>The installed version, declared constraint, action ref or image tag.</summary>
    public required string Text { get; init; }
    public BrowserDependencyReferenceKind? ReferenceKind { get; init; }
    public BrowserDependencyKind? Scope { get; init; }
    public BrowserDependencySourceKind? SourceKind { get; init; }
    /// <summary>The lockfile of an instance, the file of a requirement.</summary>
    public required string Path { get; init; }
    public string? Location { get; init; }
    /// <summary>The package ordinal of an instance, the requirement ordinal of a requirement.</summary>
    public int? Ordinal { get; init; }
    /// <summary>The rows one level below.</summary>
    public required int Requirements { get; init; }
    /// <summary>The instance is already on the row's path.</summary>
    public required bool Cycle { get; init; }
    public BrowserDependencyRowSecurity? Security { get; init; }
    /// <summary>The contexts of its file the row is limited to; empty when it applies to the whole file.</summary>
    public required IReadOnlyList<string> Contexts { get; init; }
    /// <summary>A workflow row's uses of its action and ref, and the workflow files they are in; one otherwise.</summary>
    public required int Uses { get; init; }
    public required int Files { get; init; }
    /// <summary>Why a declared requirement row is declared; null for other rows.</summary>
    public BrowserDeclaredReason? DeclaredReason { get; init; }
}
/// <summary>
/// A row's own open and uncertain findings, whether advisories are checked for it or why not, and the affected instances below
/// it.
/// </summary>
public sealed record BrowserDependencyRowSecurity
{
    public BrowserAdvisoryCheck? Check { get; init; }
    public required long OpenFindings { get; init; }
    public required long UncertainFindings { get; init; }
    public BrowserSecuritySeverity? Severity { get; init; }
    /// <summary>The subject the row's findings carry, for the findings version filter; null when not checked.</summary>
    public string? Subject { get; init; }
    public required long Below { get; init; }
    public BrowserSecuritySeverity? BelowSeverity { get; init; }
    /// <summary>Advisory groups that affect some but not every version the row's declared range admits.</summary>
    public required long PartialOverlaps { get; init; }
}
public sealed record BrowserDependencyMatches
{
    public required IReadOnlyList<BrowserDependencyMatch> Matches { get; init; }
    /// <summary>More rows matched than were returned.</summary>
    public required bool Truncated { get; init; }
}
/// <summary>A matching row with the instances above it from its project's top level; a row no direct package reaches has no path.</summary>
public sealed record BrowserDependencyMatch
{
    public required BrowserDependencyProjectKind Project { get; init; }
    public string? ProjectPath { get; init; }
    public required IReadOnlyList<BrowserDependencyTreeRow> Path { get; init; }
    public required BrowserDependencyTreeRow Row { get; init; }
    /// <summary>The group of a row no direct package reaches; null otherwise.</summary>
    public BrowserDependencyTreeGroup? Group { get; init; }
}
/// <summary>One use of a package in a repository, for its preview.</summary>
public sealed record BrowserDependencyUse
{
    public required string Revision { get; init; }
    public string? Commit { get; init; }
    public required bool CodeReadable { get; init; }
    /// <summary>Null when the serving build has no such use.</summary>
    public BrowserDependencyTreeRow? Row { get; init; }
    public BrowserDependencyProject? Project { get; init; }
    public required IReadOnlyList<BrowserDependencyChain> Chains { get; init; }
    /// <summary>Other chains of the shortest length.</summary>
    public required long OtherChains { get; init; }
    public required IReadOnlyList<BrowserDependencyTreeRow> DependsOn { get; init; }
    public required IReadOnlyList<BrowserDependencyTreeRow> RequiredBy { get; init; }
    public required IReadOnlyList<BrowserDependencyDeclaration> Declarations { get; init; }
    /// <summary>The instance's directness in its lockfile; null for a requirement row.</summary>
    public BrowserDependencyDirectness? Directness { get; init; }
}
/// <summary>An evidenced chain inside one lockfile from a direct package down to the use.</summary>
public sealed record BrowserDependencyChain
{
    public required IReadOnlyList<BrowserDependencyTreeRow> Steps { get; init; }
    /// <summary>The lockfile contexts in which the whole chain holds; empty for a lockfile without contexts.</summary>
    public required IReadOnlyList<string> Contexts { get; init; }
}
public sealed record BrowserDependencyDeclaration
{
    public required string Path { get; init; }
    /// <summary>The constraint as written in <c>Path</c>.</summary>
    public required string Constraint { get; init; }
    public BrowserDependencyKind? Scope { get; init; }
    public required BrowserDependencySpecification Specification { get; init; }
}
/// <summary>The packages repositories with DependenciesRead use; finding counts are present with SecurityRead on a using repository.</summary>
public sealed record BrowserPackageDirectoryPage
{
    public required IReadOnlyList<BrowserPackageDirectoryRow> Rows { get; init; }
    public string? NextCursor { get; init; }
    public required long Total { get; init; }
    public required long AnalysedRepositories { get; init; }
}
public sealed record BrowserPackageDirectoryRow
{
    public required BrowserDependencyEcosystem Ecosystem { get; init; }
    public required string CanonicalName { get; init; }
    public required string Name { get; init; }
    public required long Repositories { get; init; }
    public required long Versions { get; init; }
    /// <summary>At most three installed versions, newest first, or declared texts when none is installed.</summary>
    public required IReadOnlyList<string> Newest { get; init; }
    public long? OpenFindings { get; init; }
    public long? UncertainFindings { get; init; }
    public BrowserSecuritySeverity? Severity { get; init; }
}
/// <summary>A page of repositories using a package, each with its uses.</summary>
public sealed record BrowserPackageUsePage
{
    public required IReadOnlyList<BrowserPackageUseRepository> Repositories { get; init; }
    public string? NextCursor { get; init; }
    public required long Total { get; init; }
    /// <summary>The first page's revision; later pages fail with a conflict when it changed.</summary>
    public required string Revision { get; init; }
}
public sealed record BrowserPackageUseRepository
{
    public required string RepositoryId { get; init; }
    public required string RepositoryName { get; init; }
    public required bool SecurityReadable { get; init; }
    public required IReadOnlyList<BrowserPackageUse> Uses { get; init; }
}
public sealed record BrowserPackageUse
{
    public required string Path { get; init; }
    public required BrowserPackageOrigin Origin { get; init; }
    public required string Text { get; init; }
    public required BrowserDependencyDirectness Directness { get; init; }
    public BrowserDependencyKind? Kind { get; init; }
    public string? Location { get; init; }
    /// <summary>The names from the lockfile's top to the package's parent on the shortest chain; empty for a direct use.</summary>
    public required IReadOnlyList<string> Via { get; init; }
    /// <summary>Whether an installed use has an evidenced chain.</summary>
    public required bool Chained { get; init; }
    public required long OpenFindings { get; init; }
    public required long UncertainFindings { get; init; }
    public BrowserSecuritySeverity? Severity { get; init; }
    /// <summary>Why the use is declared; set exactly for a declared use.</summary>
    public BrowserDeclaredReason? DeclaredReason { get; init; }
    /// <summary>Advisory groups that affect some but not every version a declared range admits.</summary>
    public required long PartialOverlaps { get; init; }
}
