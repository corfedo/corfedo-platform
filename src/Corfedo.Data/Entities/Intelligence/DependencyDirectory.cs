using System.Collections;

namespace Corfedo.Data.Entities.Intelligence;

/// <summary>
/// The workspace package directory's state for one tenant: the lowest free repository ordinal, the length of every dense
/// repository set, the grouping version of its uses, and the requests and progress of its rebuild. The directory tables are
/// rebuildable from the included builds' evidence and findings.
/// </summary>
public sealed class DependencyDirectory
{
    public Guid TenantId { get; set; }
    // Increased by every change of the directory; diagnostics only.
    public long Revision { get; set; }
    // The lowest ordinal no included repository holds, which the next first-included repository receives.
    public int NextOrdinal { get; set; }
    // Bits of every dense set of the tenant: a multiple of 1,024 above the highest assigned ordinal.
    public int SetLength { get; set; }
    // The grouping version every repository's uses were last regrouped with by a rebuild, or that a new directory starts with.
    public int Grouping { get; set; }
    // Increased by an operator to request a rebuild; a rebuild is due while it exceeds RebuildConvergedRevision.
    public long RebuildRequestedRevision { get; set; }
    // The requested revision the last finished rebuild started from.
    public long RebuildConvergedRevision { get; set; }
    // The requested revision and grouping version the running rebuild started from, and the last repository it regrouped; null
    // when no rebuild runs.
    public long? RebuildClaimedRevision { get; set; }
    public int? RebuildGrouping { get; set; }
    public long? RebuildAfter { get; set; }
    // When and why the last rebuild failed to recompute the rollup; cleared by a rebuild that finishes.
    public DateTimeOffset? RebuildFailedAt { get; set; }
    public string? RebuildError { get; set; }
}

/// <summary>A repository the directory has seen: its set ordinal and the build and findings it currently includes.</summary>
public sealed class DependencyDirectoryRepository
{
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    // Unique per tenant; a repository that stops including a build gives its row and ordinal up, and the lowest free ordinal is
    // reused.
    public int Ordinal { get; set; }
    // The build the repository's uses and its directory contribution were grouped from.
    public Guid? IncludedBuildId { get; set; }
    public DateTimeOffset? FindingsIncludedAt { get; set; }
}

/// <summary>
/// One use identity of a package in a repository's included build: an installed version, a declared constraint or an action
/// reference, with the instance or requirement rows it collapses. Written by the directory job with the repository's
/// contribution; local sources have none.
/// </summary>
public sealed class DependencyDirectoryUse
{
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public DependencyEcosystem Ecosystem { get; set; }
    public string CanonicalName { get; set; } = "";
    public PackageOrigin Origin { get; set; }
    // The installed version, or the effective constraint (supplied by another file of the checkout, else as written), possibly empty.
    public string Text { get; set; } = "";
    // The smallest display name of the collapsed rows.
    public string Name { get; set; } = "";
    // The strongest directness of the collapsed rows.
    public DependencyDirectness Directness { get; set; }
    public int Instances { get; set; }
}

// What in an analysed build can hide a package use: dependency files not parsed, and manifests of an ecosystem with a lockfile
// format that no lockfile owns (none at or above them, or one above that does not name them), whose transitive uses are not
// recorded.
public enum DependencyCoverageGap : short { FilesNotParsed, ManifestsWithoutLockfile, OwnershipNotEstablished }

/// <summary>
/// The files of one gap kind and ecosystem in a repository's included build. Written by the directory job with the repository's
/// uses; kinds without files have no row.
/// </summary>
public sealed class DependencyDirectoryGap
{
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public DependencyEcosystem Ecosystem { get; set; }
    public DependencyCoverageGap Kind { get; set; }
    public int Files { get; set; }
}

/// <summary>
/// A package of the workspace with the set of repositories whose included build uses it and the findings over them.
/// The set is sparse (sorted ordinals) up to the sparse limit and dense (a bit string) above it; a row without using
/// repositories carries findings only and has neither.
/// </summary>
public sealed class DependencyWorkspacePackage
{
    public Guid TenantId { get; set; }
    public DependencyEcosystem Ecosystem { get; set; }
    public string CanonicalName { get; set; } = "";
    public string Name { get; set; } = "";
    public int[]? Members { get; set; }
    public BitArray? MemberBits { get; set; }
    // The set's cardinality, stored for the ranking index.
    public int Repositories { get; set; }
    // Version rows of the package with using repositories.
    public int Versions { get; set; }
    // At most three installed versions newest first, or the first declared texts.
    public string[] Newest { get; set; } = [];
    public int Open { get; set; }
    public int Uncertain { get; set; }
    // Unresolved, undismissed findings per severity rank 0–5.
    public int[] RankCounts { get; set; } = new int[6];
    // The highest rank with findings, -1 without; stored for the ranking index.
    public short MaxRank { get; set; }
}

/// <summary>A use identity of a workspace package with the number of including repositories that have it.</summary>
public sealed class DependencyWorkspaceVersion
{
    public Guid TenantId { get; set; }
    public DependencyEcosystem Ecosystem { get; set; }
    public string CanonicalName { get; set; } = "";
    public PackageOrigin Origin { get; set; }
    public string Text { get; set; } = "";
    // The smallest name of the uses.
    public string Name { get; set; } = "";
    // The uses holding Name; the uses are read again for the next smallest name only when it reaches zero.
    public int NameUses { get; set; }
    public int Repositories { get; set; }
}

/// <summary>One repository's findings of one package as the directory currently includes them; only packages with findings.</summary>
public sealed class DependencyDirectoryFinding
{
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public DependencyEcosystem Ecosystem { get; set; }
    public string CanonicalName { get; set; } = "";
    public int Open { get; set; }
    public int Uncertain { get; set; }
    public int[] RankCounts { get; set; } = new int[6];
    public short MaxRank { get; set; }
}
