namespace Corfedo.Data.Entities.Intelligence;

/// <summary>
/// The security overview's read model state for one tenant: the row every maintenance run and rebuild locks, and the
/// version of the shape and grouping of the tenant's rows. The read model tables are derived from findings and
/// rebuildable from them.
/// </summary>
public sealed class SecurityWorkspace
{
    public Guid TenantId { get; set; }
    // The read model version the rows were built with; 0 while the tenant's first rebuild has not finished.
    public int Version { get; set; }
}

/// <summary>A repository whose findings the read model reflects.</summary>
public sealed class SecurityRepository
{
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    // The newest ChangedAt of the repository's findings the rows reflect; null when it had no findings.
    public DateTimeOffset? FindingsChangedAt { get; set; }
}

/// <summary>
/// One repository's open and uncertain, undismissed findings of one package version and advisory group. Counts per
/// severity rank hold open findings; concrete findings have an installed or declared version.
/// </summary>
public sealed class SecurityRepositoryKey
{
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public DependencyEcosystem Ecosystem { get; set; }
    public string CanonicalName { get; set; } = "";
    public string Subject { get; set; } = "";
    public long GroupId { get; set; }
    // The smallest package name of the open findings, or of the uncertain ones without open findings.
    public string PackageName { get; set; } = "";
    public int Open { get; set; }
    public int Uncertain { get; set; }
    // Open findings per severity rank 0–5.
    public int[] OpenRanks { get; set; } = new int[6];
    // Concrete open findings per severity rank 0–5.
    public int[] ConcreteRanks { get; set; } = new int[6];
    public int Concrete { get; set; }
    // Open findings of installed packages.
    public int Installed { get; set; }
    // The highest rank of OpenRanks and of ConcreteRanks with a count, -1 without.
    public short MaxRank { get; set; }
    public short ConcreteMaxRank { get; set; }
}

/// <summary>One repository's open and uncertain, undismissed findings of one severity rank and directness.</summary>
public sealed class SecurityRepositorySeverityCount
{
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public short SeverityRank { get; set; }
    public DependencyDirectness Directness { get; set; }
    public int Open { get; set; }
    public int Uncertain { get; set; }
}

/// <summary>The sum of the repositories' rows of one package version and advisory group.</summary>
public sealed class SecurityWorkspaceKey
{
    public Guid TenantId { get; set; }
    public DependencyEcosystem Ecosystem { get; set; }
    public string CanonicalName { get; set; } = "";
    public string Subject { get; set; } = "";
    public long GroupId { get; set; }
    // Repositories with open findings of the key.
    public int Repositories { get; set; }
    public int Open { get; set; }
    public int Uncertain { get; set; }
    public int[] OpenRanks { get; set; } = new int[6];
    public int[] ConcreteRanks { get; set; } = new int[6];
    public int Concrete { get; set; }
    public int Installed { get; set; }
    // The highest rank of OpenRanks with a count, -1 without; stored for the ranking index.
    public short MaxRank { get; set; }
}

/// <summary>
/// A package version's concrete open findings over the workspace keys, the bound of the upgrade walk; only versions with
/// concrete open findings.
/// </summary>
public sealed class SecurityWorkspaceVersion
{
    public Guid TenantId { get; set; }
    public DependencyEcosystem Ecosystem { get; set; }
    public string CanonicalName { get; set; } = "";
    public string Subject { get; set; } = "";
    public int[] ConcreteRanks { get; set; } = new int[6];
    public int ConcreteOpen { get; set; }
    public short ConcreteMaxRank { get; set; }
    public int Installed { get; set; }
}
