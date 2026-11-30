using System.ComponentModel;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Vulnerabilities;

namespace Corfedo.Tools.Records;

/// <summary>list_dependencies: a page of the packages a repository uses at its serving revision, in name order.</summary>
public sealed record ListDependenciesResult
{
    public required string Repository { get; init; }
    public string? Revision { get; init; }
    [Description("such as scanned or partial")]
    public required string DependencyState { get; init; }
    [Description("why the analysis failed")]
    public string? Error { get; init; }
    [Description("absent without security access")]
    public string? SecurityState { get; init; }
    [Description("what in the repository can hide a use")]
    public required IReadOnlyList<GapCountRecord> Gaps { get; init; }
    public required IReadOnlyList<DependencyRecord> Dependencies { get; init; }
    public string? Continuation { get; init; }
}

/// <summary>One package version with one origin and directness, and the files that use it.</summary>
public sealed record DependencyRecord
{
    [Description("ecosystem/name")]
    public required string Package { get; init; }
    public required string Version { get; init; }
    public required PackageOrigin Origin { get; init; }
    public required DependencyDirectness Directness { get; init; }
    public string? Kind { get; init; }
    [Description("absent without security access")]
    public DependencySecurity? Security { get; init; }
    public required IReadOnlyList<DependencyFileRecord> Files { get; init; }
}

/// <summary>A lockfile or manifest with the uses of a row in it.</summary>
public sealed record DependencyFileRecord
{
    [Description("absent when its build has no known commit")]
    public string? Ref { get; init; }
    public required string Path { get; init; }
    [Description("why a declared row's uses have no installed version")]
    public DeclaredReason? Declared { get; init; }
    public required IReadOnlyList<DependencyUseRecord> Uses { get; init; }
}

public sealed record DependencyUseRecord
{
    [Description("a line or an installed path")]
    public string? Location { get; init; }
    [Description("jobs, stages, target frameworks or configurations the use is limited to; empty: all")]
    public required IReadOnlyList<string> Contexts { get; init; }
    [Description("version from another file, condition, or why the constraint is not checked")]
    public string? Specification { get; init; }
}

public sealed record DependencySecurity
{
    [Description("\"checked\", or why advisories are not matched, such as \"commit or digest pin\" or \"declared range\"; an unchecked row has no findings")]
    public required string Check { get; init; }
    public required long Open { get; init; }
    public required long Uncertain { get; init; }
    [Description("highest of open and uncertain")]
    public string? Severity { get; init; }
    [Description("advisories that affect some but not every version a declared range allows; absent when none")]
    public long? PartialOverlaps { get; init; }
}

/// <summary>
/// find_package: for one package its versions in use and a page of rows, one per repository, version and kind of use; for an ecosystem
/// alone a page of its packages; otherwise the matching package names. A continued page has only rows or packages.
/// </summary>
public sealed record FindPackageResult
{
    [Description("ecosystem/name when one package matched")]
    public string? Package { get; init; }
    public long? UsedBy { get; init; }
    [Description("using repositories that only declare the package, with no installed version")]
    public long? DeclaredOnly { get; init; }
    [Description("what limits the answer; absent on a continued page")]
    public CoverageRecord? Coverage { get; init; }
    public required IReadOnlyList<PackageVersionRecord> Versions { get; init; }
    [Description("rows or packages, over all pages")]
    public long? Total { get; init; }
    public required IReadOnlyList<PackageRowRecord> Rows { get; init; }
    [Description("candidates when no single package matched")]
    public required IReadOnlyList<PackageNameRecord> Names { get; init; }
    public required bool MoreNames { get; init; }
    [Description("an ecosystem given alone: its packages, those with findings first, then by repositories")]
    public required IReadOnlyList<PackageListRecord> Packages { get; init; }
    public string? Continuation { get; init; }
}

/// <summary>The coverage that limits a dependency answer: no recorded use outside it does not mean no use.</summary>
public sealed record CoverageRecord
{
    public required long Analysed { get; init; }
    [Description("analysed and not analysed")]
    public required long Repositories { get; init; }
    [Description("repositories not analysed, by state; not known to use or not use anything")]
    public required IReadOnlyList<StateCountRecord> NotAnalysed { get; init; }
    [Description("what in the analysed repositories can hide a use")]
    public required IReadOnlyList<GapCountRecord> Gaps { get; init; }
    [Description("ecosystems without a lockfile, whose transitive uses are never recorded")]
    public required IReadOnlyList<string> TransitiveNotRecorded { get; init; }
}

public sealed record StateCountRecord
{
    public required string State { get; init; }
    public required long Repositories { get; init; }
}

/// <summary>Files of one ecosystem that can hide a use, for one reason.</summary>
public sealed record GapCountRecord
{
    public required string Ecosystem { get; init; }
    public required string Gap { get; init; }
    public required long Files { get; init; }
    public required long Repositories { get; init; }
}

/// <summary>A version in use with the repositories using it, each counted once by its strongest directness.</summary>
public sealed record PackageVersionRecord
{
    public required string Version { get; init; }
    public required PackageOrigin Origin { get; init; }
    public required long Repositories { get; init; }
    public required long Direct { get; init; }
    public required long Transitive { get; init; }
    public required long Unknown { get; init; }
}

/// <summary>One repository's use of one version with one origin and directness, and the files that use it.</summary>
public sealed record PackageRowRecord
{
    public required string Repository { get; init; }
    public required string Version { get; init; }
    public required PackageOrigin Origin { get; init; }
    public required DependencyDirectness Directness { get; init; }
    [Description("of the first use")]
    public string? Kind { get; init; }
    [Description("first three; list_dependencies lists all")]
    public required IReadOnlyList<PackageFileRecord> Files { get; init; }
    public required int MoreFiles { get; init; }
    [Description("findings in the other files")]
    public required IReadOnlyList<PackageFinding> MoreFindings { get; init; }
}

/// <summary>A lockfile or manifest with the row's uses in it and the unresolved findings of the package in it.</summary>
public sealed record PackageFileRecord
{
    [Description("absent when its build has no known commit")]
    public string? Ref { get; init; }
    public required string Path { get; init; }
    [Description("why a declared row's uses have no installed version")]
    public DeclaredReason? Declared { get; init; }
    public required IReadOnlyList<DependencyUseRecord> Uses { get; init; }
    [Description("empty without security access")]
    public required IReadOnlyList<PackageFinding> Findings { get; init; }
    [Description("advisories that affect some but not every version the file's declared range allows; absent when none")]
    public long? PartialOverlaps { get; init; }
}

public sealed record PackageFinding
{
    public required string Advisory { get; init; }
    public required SecurityFindingState State { get; init; }
    public required string Severity { get; init; }
    public required long Finding { get; init; }
}

public sealed record PackageNameRecord
{
    [Description("ecosystem/name")]
    public required string Package { get; init; }
    [Description("as files write it")]
    public required string Name { get; init; }
}

/// <summary>A package of an ecosystem with the repositories using it and its versions in use.</summary>
public sealed record PackageListRecord
{
    [Description("ecosystem/name")]
    public required string Package { get; init; }
    [Description("as files write it")]
    public required string Name { get; init; }
    public required long Repositories { get; init; }
    [Description("installed versions, declared requirements and action refs in use")]
    public required long Versions { get; init; }
    [Description("up to three installed, newest first, else declared; empty is any version")]
    public required IReadOnlyList<string> Newest { get; init; }
    [Description("absent without security access")]
    public long? Open { get; init; }
    public long? Uncertain { get; init; }
    [Description("highest of open and uncertain")]
    public string? Severity { get; init; }
}
