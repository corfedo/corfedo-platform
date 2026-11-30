namespace Corfedo.Channel.Api;

// One advisory with its records, affected packages and weaknesses, and its unresolved findings in the caller's repositories.
public sealed record Advisory
{
    public required SecurityAdvisoryHeading Heading { get; init; }
    public required IReadOnlyList<string> Aliases { get; init; }
    public required IReadOnlyList<AdvisoryRecord> Records { get; init; }
    public decimal? CvssV3Score { get; init; }
    public string? CvssV3Vector { get; init; }
    public required IReadOnlyList<AdvisoryPackage> AffectedPackages { get; init; }
    public required IReadOnlyList<AdvisoryRepositoryFindings> AffectedInWorkspace { get; init; }
    public required bool AffectedTruncated { get; init; }
    public required IReadOnlyList<AdvisoryWeakness> Weaknesses { get; init; }
    // The release of MITRE's CWE list the weakness names and summaries come from; its content is © The MITRE Corporation.
    public AdvisoryWeaknessCatalogue? WeaknessCatalogue { get; init; }
}

public sealed record AdvisoryWeaknessCatalogue
{
    public required string Version { get; init; }
    public required DateTimeOffset Released { get; init; }
}

// One database record of the advisory; Active is false for a withdrawn or superseded record.
public sealed record AdvisoryRecord
{
    public required AdvisorySource Source { get; init; }
    public string? Summary { get; init; }
    public string? Details { get; init; }
    public DateTimeOffset? Published { get; init; }
    public required DateTimeOffset Modified { get; init; }
    public DateTimeOffset? Withdrawn { get; init; }
    public required bool Active { get; init; }
    public required SecuritySeverity Severity { get; init; }
    public required IReadOnlyList<string> Cwes { get; init; }
    public required IReadOnlyList<AdvisoryReference> References { get; init; }
}

public sealed record AdvisoryReference
{
    public required string Type { get; init; }
    public required string Url { get; init; }
}

public sealed record AdvisoryRepositoryFindings
{
    public required string Repository { get; init; }
    public required IReadOnlyList<SecurityFinding> Findings { get; init; }
}

// A CWE the advisory names; Name and Summary are absent when the CWE list has no such entry.
public sealed record AdvisoryWeakness
{
    public required string CweId { get; init; }
    public string? Name { get; init; }
    public string? Summary { get; init; }
}
