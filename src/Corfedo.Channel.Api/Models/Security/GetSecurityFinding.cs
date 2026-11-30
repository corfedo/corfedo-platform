namespace Corfedo.Channel.Api;

public sealed record GetSecurityFinding
{
    public required string Repository { get; init; }
    public required string FindingId { get; init; }
}

// One finding with its evidence: the advisory entries it matched, where the package occurs, the evidenced dependency path, declarations,
// dismissal and resolution. EvidenceCommit is the commit the evidence was read at.
public sealed record SecurityFindingDetail
{
    public required SecurityFinding Finding { get; init; }
    public required SecurityMatchKind MatchKind { get; init; }
    public SecurityUncertainReason? UncertainReason { get; init; }
    public SecurityResolution? Resolution { get; init; }
    public DateTimeOffset? ResolvedAt { get; init; }
    public required DateTimeOffset LastSeenAt { get; init; }
    public string? EvidenceCommit { get; init; }
    public required RepositorySecurityState CoverageState { get; init; }
    public required IReadOnlyList<SecurityMatchedEntry> Matches { get; init; }
    public required IReadOnlyList<SecurityFindingInstance> Instances { get; init; }
    public SecurityDependencyPath? Path { get; init; }
    public required IReadOnlyList<SecurityDeclaration> Declarations { get; init; }
    public SecurityDismissal? Dismissal { get; init; }
    // The advisory's other findings in the repository.
    public required IReadOnlyList<SecurityFinding> RelatedFindings { get; init; }
}

public sealed record SecurityMatchedEntry
{
    public required AdvisorySource Source { get; init; }
    public required SecurityMatchKind MatchKind { get; init; }
    public required IReadOnlyList<SecurityAffectedRange> Ranges { get; init; }
    public required IReadOnlyList<string> FixedVersions { get; init; }
}

public sealed record SecurityAffectedRange
{
    public required AdvisoryRangeKind Kind { get; init; }
    public required IReadOnlyList<SecurityRangeEvent> Events { get; init; }
}

public sealed record SecurityRangeEvent
{
    public required AdvisoryRangeEventKind Kind { get; init; }
    public required string Value { get; init; }
}

public sealed record SecurityFindingInstance
{
    public required string Path { get; init; }
    public string? Location { get; init; }
    public bool? Direct { get; init; }
    public required string Version { get; init; }
}

// One dependency path from a direct dependency to the package, and how many other paths there are.
public sealed record SecurityDependencyPath
{
    public required IReadOnlyList<SecurityPathStep> Steps { get; init; }
    public required int OtherPaths { get; init; }
}

public sealed record SecurityPathStep
{
    public required string Name { get; init; }
    public required string Version { get; init; }
}

// A manifest requirement behind the finding, with its constraint as written in Path and what it states beyond it;
// IntroducesTransitive marks a requirement on a package that brings it in.
public sealed record SecurityDeclaration
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    public required string Constraint { get; init; }
    public required bool IntroducesTransitive { get; init; }
    public required DeclarationSpecification Specification { get; init; }
}

public sealed record SecurityDismissal
{
    public required SecurityDismissalReason Reason { get; init; }
    public string? Comment { get; init; }
    public string? DismissedBy { get; init; }
    public required DateTimeOffset DismissedAt { get; init; }
}

// The advisory database record an entry comes from, with its licence and record address.
public sealed record AdvisorySource
{
    public required string OsvId { get; init; }
    public required string Database { get; init; }
    public required string Licence { get; init; }
    public required string RecordUrl { get; init; }
}
