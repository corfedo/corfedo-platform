namespace Corfedo.Data.Entities.Catalog;

public sealed class RepositoryIndexConfiguration
{
    public Guid TenantId { get; set; }
    public long RepositoryId { get; set; }
    public string RefSelector { get; set; } = "HEAD";
    public IndexingSettings Settings { get; set; } = new();
    // SHA-256 of the canonical repository index settings; the ref selector selects commits and is not hashed.
    public byte[] SettingsHash { get; set; } = [];
    public long Revision { get; set; } = 1;
}

/// <summary>A repository's stored index settings.</summary>
public sealed class IndexingSettings
{
    public string[] ExcludeOverrides { get; set; } = [];
    public string[] IncludeOverrides { get; set; } = [];
    public int MaxFileBytes { get; set; } = 8 * 1024 * 1024;
    public int MaxPartitionBytes { get; set; } = 8 * 1024 * 1024;
    public int IdentifierBudgetPerModule { get; set; } = 4096;
    public int ImportBudgetPerModule { get; set; } = 4096;
    public bool DependenciesEnabled { get; set; } = true;
    public bool IncludeDependencyFiles { get; set; } = true;
}

/// <summary>
/// Every value a build's assignment sends: the repository settings, the effective workspace values and the platform build policy. The keys
/// are flat, so SQL reads repository settings such as <c>DependenciesEnabled</c> by name.
/// </summary>
public sealed class CapturedIndexingSettings
{
    public string[] BaseExcludes { get; set; } = [];
    public string[] StoredPatterns { get; set; } = [];
    public string[] ExcludeOverrides { get; set; } = [];
    public string[] IncludeOverrides { get; set; } = [];
    public int MaxFileBytes { get; set; } = 8 * 1024 * 1024;
    public int MaxPartitionBytes { get; set; } = 8 * 1024 * 1024;
    public int IdentifierBudgetPerModule { get; set; } = 4096;
    public int ImportBudgetPerModule { get; set; } = 4096;
    public bool DependenciesEnabled { get; set; } = true;
    public bool IncludeDependencyFiles { get; set; } = true;
    public bool MaskCredentials { get; set; } = true;
    public int MaxDependencyFileBytes { get; set; } = 8 * 1024 * 1024;
    // Dense-file thresholds; 0 turns a threshold off.
    public int DenseMinFileBytes { get; set; }
    public int DenseLongLineBytes { get; set; }
    public int DenseLongLinePercent { get; set; }
    public int DenseEncodedPercent { get; set; }
}
