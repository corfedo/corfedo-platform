namespace Corfedo.Data.Entities.Intelligence;

public enum DependencyProjectionOutcome { Applied, Failed }
public enum DependencyEcosystem
{
    Npm, Cargo, Pypi, Maven, Nuget, Go, Rubygems, Packagist, Pub, Hex, Hackage, Swift, Vcpkg, Conan, Docker, Gradle, Terraform,
    GithubActions, Pulumi
}
// Checksums: a checksum list (go.sum) with hashes only, never packages or requirements. Versions: a file that states
// versions for other files' declarations and declares no dependencies (a Gradle version catalog); an outcome, never evidence.
public enum DependencyFileKind { Manifest, Lockfile, Checksums, Versions }
public enum DependencyFileOutcome { Parsed, Oversized, Malformed, NotUtf8, UnsupportedFormat, Excluded, BudgetExceeded }
public enum DependencyKind { Runtime, Dev, Build, Peer, Optional }
// The lockfile rule that links a requirement to its package: npm's node_modules lookup, Cargo's package naming, or the
// Yarn and pnpm entry the requirement names.
public enum DependencyResolution { LockfilePath, LockfileName, LockfileEntry }
public enum DependencySourceKind : short { Registry, Git, Oci, Url, Local }
// Version: one version. Range: several. Symbolic: a movable name. Commit and Digest: content-addressed. Location: only a
// URL or path identifies the content.
public enum DependencyReferenceKind : short { Version, Range, Symbolic, Commit, Digest, Location }
// What a recorded hash covers and how it was computed; different kinds are never comparable.
public enum DependencyHashKind : short
{
    NpmIntegrity, YarnTarballSha1, YarnCacheChecksum, CargoCrate, NugetContent, PythonDistribution, ComposerDist, PubArchive,
    HexInner, HexOuter, GemFile, StackCabalFile, StackPantryTree, GoModuleH1, GoModH1, TerraformH1, TerraformZip
}
public enum DependencyHashAlgorithm : short { Sha1, Sha256, Sha384, Sha512 }
// How firmly a version or range declaration binds the resolver: Strict, the resolver picks inside the set; Minimum, a lower
// bound it may exceed; Preferred, a request dependency mediation may replace.
public enum DependencyStrength : short { Strict, Minimum, Preferred }
// Why a requirement's constraint is not classified: nothing written or supplied, an undefined property or catalog alias, a
// version managed outside the checkout, or a form the engine does not classify.
public enum DependencyGapKind : short { Empty, UnresolvedProperty, CatalogAlias, ManagedOutsideCheckout, UnsupportedForm }
public enum PublishedPackageSource { ExplicitId, AssemblyName, FilenameStem, ManifestName, SetupLiteral, SetupConditional }
// Whether a parsed lockfile owns a parsed manifest: Owned, no lockfile of its ecosystem at or above its directory
// (NoLockfile), or a lockfile above it that does not name it (NotEstablished).
public enum ManifestOwnership : short { Owned, NoLockfile, NotEstablished }
// How a directory row uses a package: an installed version, a declared constraint no lockfile resolves, or an action reference.
public enum PackageOrigin : short { Installed, Declared, Action }
// Direct: a lockfile root. Transitive: the lockfile or its manifest states it is not direct, or a root reaches it. Unknown:
// neither; never shown as transitive.
public enum DependencyDirectness : short { Direct, Transitive, Unknown }

/// <summary>
/// The dependency projection of one exact accepted build. Its evidence rows commit with it and are immutable; a failed
/// projection has an error code and no evidence.
/// </summary>
public sealed class DependencyProjectionVersion
{
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public Guid BuildId { get; set; }
    public DependencyProjectionOutcome Outcome { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset CompletedAt { get; set; }
}

/// <summary>A recognized dependency file of the build and its extraction outcome. Only parsed files have evidence.</summary>
public sealed class DependencyFile
{
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public Guid BuildId { get; set; }
    public int FileOrdinal { get; set; }
    public string Path { get; set; } = "";
    public DependencyEcosystem Ecosystem { get; set; }
    public DependencyFileKind Kind { get; set; }
    // The file format, with its version when the engine identified it, for example npm-lock-v3.
    public string Format { get; set; } = "";
    public long Bytes { get; set; }
    public DependencyFileOutcome Outcome { get; set; }
    public string? Code { get; set; }
    // The lockfile ownership of a parsed manifest, decided from the build's evidence when it is written; null for other files.
    public ManifestOwnership? Ownership { get; set; }
    // The parsed lockfile that covers a parsed manifest (Owned), decided with Ownership; null for other files and for a manifest
    // no lockfile covers.
    public int? CoveringLockfileOrdinal { get; set; }
}

/// <summary>
/// One installed instance from a lockfile. Two versions, or two copies of one version at different locations, are distinct
/// rows; a declared-only dependency is a requirement, never a package.
/// </summary>
public sealed class DependencyPackage
{
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public Guid BuildId { get; set; }
    public int PackageOrdinal { get; set; }
    public int FileOrdinal { get; set; }
    public DependencyEcosystem Ecosystem { get; set; }
    public string? Namespace { get; set; }
    public string Name { get; set; } = "";
    // The name by the ecosystem's advisory naming rule, as findings store it; usage reads join on (Ecosystem, CanonicalName).
    public string CanonicalName { get; set; } = "";
    // The exact installed version; empty when the lockfile records none.
    public string Version { get; set; } = "";
    // The lockfile-local identity where the format has one.
    public string? Location { get; set; }
    // Null when the format does not state the kind or directness.
    public DependencyKind? Kind { get; set; }
    public bool? IsDirect { get; set; }
    // Whether the package is direct, transitive or neither in its lockfile's graph (DependencyEvidenceCopy), decided once
    // when the build's evidence is written; every reader takes directness from it.
    public DependencyDirectness Directness { get; set; }
    public DependencySourceKind? SourceKind { get; set; }
    // The sanitized locator: a git or archive URL, a local path, or the registry identity the entry states.
    public string? Source { get; set; }
    public DependencyReferenceKind? ReferenceKind { get; set; }
    // A git revision, branch or tag, or an OCI digest stated apart from the version.
    public string? Reference { get; set; }
    // The file's contexts that contain the instance (NuGet target sections, Gradle configurations), by ordinal in ascending
    // order; empty when the format names none.
    public int[] ContextOrdinals { get; set; } = [];
}

/// <summary>
/// A dependency constraint stated by a file's own project (no source package) or by an installed package. It resolves to a
/// package of the same file only by the lockfile format's own rule; otherwise its path is unavailable.
/// </summary>
public sealed class DependencyRequirement
{
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public Guid BuildId { get; set; }
    public int RequirementOrdinal { get; set; }
    public int FileOrdinal { get; set; }
    public int? FromPackageOrdinal { get; set; }
    public DependencyEcosystem Ecosystem { get; set; }
    public string? Namespace { get; set; }
    public string Name { get; set; } = "";
    // The name by the ecosystem's advisory naming rule, as findings store it.
    public string CanonicalName { get; set; } = "";
    // The constraint as written, possibly empty.
    public string Constraint { get; set; } = "";
    public DependencyKind? Kind { get; set; }
    public int? ResolvedPackageOrdinal { get; set; }
    public DependencyResolution? Resolution { get; set; }
    public DependencySourceKind? SourceKind { get; set; }
    public string? Source { get; set; }
    // Classifies SuppliedValue, or Constraint when nothing is supplied; null exactly when GapKind says why.
    public DependencyReferenceKind? ReferenceKind { get; set; }
    public string? Reference { get; set; }
    // The context the requirement is stated in (a NuGet target section, a workflow job, a Dockerfile stage); null when the
    // format names none. It is one of the contexts of the packages it links, so a path along one context stays in it or
    // continues into a context that refines it.
    public int? ContextOrdinal { get; set; }
    // Set exactly for Version and Range reference kinds.
    public DependencyStrength? Strength { get; set; }
    // The single version the declaration names: the version of a one-version form, or the lower bound a bare minimum names.
    public string? Version { get; set; }
    // The constraint another declaration in the checkout supplies when the requirement's own is empty or a property
    // reference, with properties substituted; the path is the file that states it, the property set when the declaration
    // names exactly one.
    public string? SuppliedValue { get; set; }
    public string? SuppliedPath { get; set; }
    public string? SuppliedProperty { get; set; }
    // The condition as written when the file makes the declaration conditional (an MSBuild condition, a Maven profile id, a
    // PEP 508 marker); never evaluated.
    public string? Condition { get; set; }
    public DependencyGapKind? GapKind { get; set; }
    public string? GapDetail { get; set; }
    // A root requirement whose name a lockfile covering its file records, so the lockfile's packages stand for it and it is not a
    // declared use; decided when the evidence is written. False for package requirements and in builds written without it.
    public bool RecordedByLockfile { get; set; }

    /// <summary>The constraint the reference kind classifies.</summary>
    public string EffectiveConstraint => SuppliedValue ?? Constraint;
}

/// <summary>
/// A named part of one file that its format resolves or declares on its own. A context that refines another resolves over that
/// context's graph and adds its own edges, as a NuGet framework and runtime section does over its framework section.
/// </summary>
public sealed class DependencyContext
{
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public Guid BuildId { get; set; }
    public int ContextOrdinal { get; set; }
    public int FileOrdinal { get; set; }
    // The name as the file writes it, unique within the file.
    public string Name { get; set; } = "";
    // The context of the same file this one refines; that context refines none.
    public int? RefinesContextOrdinal { get; set; }
}

/// <summary>
/// One hash token a file states, with exactly one owner: a package, a requirement, or a name and version in a checksums
/// file. A recorded hash is evidence the file states; nothing verifies it.
/// </summary>
public sealed class DependencyHash
{
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public Guid BuildId { get; set; }
    public int HashOrdinal { get; set; }
    public int FileOrdinal { get; set; }
    public int? PackageOrdinal { get; set; }
    public int? RequirementOrdinal { get; set; }
    public string? Name { get; set; }
    public string? Version { get; set; }
    public DependencyHashKind Kind { get; set; }
    // Null when the token names an algorithm outside the closed list.
    public DependencyHashAlgorithm? Algorithm { get; set; }
    // The token exactly as written, including its prefix.
    public string Value { get; set; } = "";
}

/// <summary>A package the repository itself publishes, as named by one of its files.</summary>
public sealed class PublishedDependencyPackage
{
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public Guid BuildId { get; set; }
    public int PackageOrdinal { get; set; }
    public int FileOrdinal { get; set; }
    public DependencyEcosystem Ecosystem { get; set; }
    public string? Namespace { get; set; }
    public string Name { get; set; } = "";
    public PublishedPackageSource Source { get; set; }
}
