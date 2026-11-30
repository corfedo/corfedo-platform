using System.ComponentModel;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Vulnerabilities;

namespace Corfedo.Tools.Records;

/// <summary>list_security_findings: a page of findings, most severe first, after the number matching before paging.</summary>
public sealed record ListSecurityFindingsResult
{
    public string? Repository { get; init; }
    public string? SecurityState { get; init; }
    [Description("across repositories: the repositories by security state; findings come only from the evaluated ones")]
    public IReadOnlyList<StateCountRecord>? Repositories { get; init; }
    [Description("what the repository's coverage did not check")]
    public IReadOnlyList<CoverageGapRecord>? Gaps { get; init; }
    public required long Matching { get; init; }
    [Description("matching is a lower bound")]
    public required bool MatchingCapped { get; init; }
    public required IReadOnlyList<FindingRecord> Findings { get; init; }
    public string? Continuation { get; init; }
}

/// <summary>Dependencies of one ecosystem a security check did not check, for one reason.</summary>
public sealed record CoverageGapRecord
{
    public required GapCategory Category { get; init; }
    public required string Ecosystem { get; init; }
    public required string Gap { get; init; }
    public required long Count { get; init; }
}

/// <summary>A vulnerability finding: an advisory matched against a package occurrence of a repository.</summary>
public sealed record FindingRecord
{
    public required string Ref { get; init; }
    [Description("finding number")]
    public required long Finding { get; init; }
    public required string Advisory { get; init; }
    public required string Severity { get; init; }
    public required SecurityFindingState State { get; init; }
    public required SecurityClassification Classification { get; init; }
    public string? Title { get; init; }
    public required string Repository { get; init; }
    [Description("ecosystem/name")]
    public required string Package { get; init; }
    public required PackageOrigin Origin { get; init; }
    public required string Version { get; init; }
    public required DependencyDirectness Directness { get; init; }
    public required string Path { get; init; }
    public required IReadOnlyList<string> Fixed { get; init; }
}

/// <summary>get_security_finding: one finding with its match, instances, dependency path, declarations and history.</summary>
public sealed record GetSecurityFindingResult
{
    public required FindingRecord Finding { get; init; }
    public string? Revision { get; init; }
    [Description("the manifest; absent without code access")]
    public string? FileRef { get; init; }
    public required string Match { get; init; }
    public string? UncertainReason { get; init; }
    public required IReadOnlyList<AffectedRecord> Affected { get; init; }
    public required IReadOnlyList<InstanceRecord> Instances { get; init; }
    [Description("name version steps from the manifest")]
    public IReadOnlyList<string>? DependencyPath { get; init; }
    public long? OtherPaths { get; init; }
    public required IReadOnlyList<DeclarationRecord> Declarations { get; init; }
    public DismissalRecord? Dismissal { get; init; }
    public string? Resolution { get; init; }
    public DateTimeOffset? Resolved { get; init; }
    public required DateTimeOffset Detected { get; init; }
    public required DateTimeOffset LastSeen { get; init; }
    public required IReadOnlyList<RelatedFinding> Related { get; init; }
}

/// <summary>An advisory record's affected ranges, as published.</summary>
public sealed record AffectedRecord
{
    public string? Package { get; init; }
    [Description("such as \"introduced 1.0 fixed 1.2\"")]
    public required IReadOnlyList<string> Ranges { get; init; }
    public required IReadOnlyList<string> Versions { get; init; }
    public required string Source { get; init; }
}

public sealed record InstanceRecord
{
    public required string Path { get; init; }
    public string? Location { get; init; }
    public required string Version { get; init; }
    public required DependencyDirectness Directness { get; init; }
}

public sealed record DeclarationRecord
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public required string Constraint { get; init; }
    [Description("declares the direct dependency that brings the package in")]
    public required bool IntroducesTransitive { get; init; }
    [Description("version from another file, condition, or why the constraint is not checked")]
    public string? Specification { get; init; }
}

public sealed record DismissalRecord
{
    public required string Reason { get; init; }
    public required DateTimeOffset Dismissed { get; init; }
    public string? Comment { get; init; }
}

/// <summary>Another finding of the same advisory in the repository.</summary>
public sealed record RelatedFinding
{
    public required long Finding { get; init; }
    public required string Version { get; init; }
    public required string Path { get; init; }
    public required SecurityFindingState State { get; init; }
}

/// <summary>list_advisories: a page of advisories, newest first, after the number matching before paging.</summary>
public sealed record ListAdvisoriesResult
{
    public required long Matching { get; init; }
    public required bool MatchingCapped { get; init; }
    public required IReadOnlyList<AdvisoryRecord> Advisories { get; init; }
    public string? Continuation { get; init; }
}

public sealed record AdvisoryRecord
{
    public required string Ref { get; init; }
    public required string Advisory { get; init; }
    public required string Severity { get; init; }
    public required SecurityClassification Classification { get; init; }
    public string? Title { get; init; }
    public DateTimeOffset? Published { get; init; }
    [Description("your repositories with unresolved findings")]
    public required long Affects { get; init; }
    public required IReadOnlyList<string> Packages { get; init; }
    public required IReadOnlyList<string> Aliases { get; init; }
}

/// <summary>get_advisory: an advisory with its scores, affected packages, the findings it causes in your repositories and references.</summary>
public sealed record GetAdvisoryResult
{
    public required string Ref { get; init; }
    public required string Advisory { get; init; }
    public required string Severity { get; init; }
    public required SecurityClassification Classification { get; init; }
    public string? Title { get; init; }
    public required IReadOnlyList<string> Aliases { get; init; }
    [Description("CVSS")]
    public required IReadOnlyList<string> Scores { get; init; }
    [Description("CWE")]
    public required IReadOnlyList<string> Weaknesses { get; init; }
    public DateTimeOffset? Published { get; init; }
    public DateTimeOffset? Modified { get; init; }
    public required IReadOnlyList<AffectedRecord> Affected { get; init; }
    public required IReadOnlyList<AdvisoryFinding> Findings { get; init; }
    [Description("list them with the advisory filter")]
    public required bool MoreFindings { get; init; }
    [Description("the repositories by security state; findings come only from the evaluated ones")]
    public required IReadOnlyList<StateCountRecord> Repositories { get; init; }
    public required IReadOnlyList<string> References { get; init; }
    public required IReadOnlyList<string> Details { get; init; }
}

public sealed record AdvisoryFinding
{
    public required string Ref { get; init; }
    public required string Repository { get; init; }
    public required long Finding { get; init; }
    public required string Version { get; init; }
    public required string Path { get; init; }
    public required SecurityFindingState State { get; init; }
}

/// <summary>Why a coverage gap's dependencies were not checked, in the words the text form uses.</summary>
public enum GapCategory { NotRead, NotSupported, NoVersionToCheck, VersionNotKnown, FormNotChecked }
