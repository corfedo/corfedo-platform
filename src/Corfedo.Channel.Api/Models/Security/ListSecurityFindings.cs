namespace Corfedo.Channel.Api;

// Findings in the caller's repositories, or in one repository. Without States, every state.
public sealed record ListSecurityFindings
{
    public string? Repository { get; init; }
    public IReadOnlyList<SecurityFindingState> States { get; init; } = [];
    public IReadOnlyList<SecuritySeverity> Severities { get; init; } = [];
    public IReadOnlyList<SecurityClassification> Classifications { get; init; } = [];
    public DependencyEcosystem? Ecosystem { get; init; }
    // An exact package name.
    public string? Package { get; init; }
    // An advisory ID or alias.
    public string? Advisory { get; init; }
    // Matches advisory IDs, titles and package names.
    public string? Query { get; init; }
    // An exact matched version, with Package.
    public string? Version { get; init; }
    public SecurityFindingSort Sort { get; init; }
    public string? Cursor { get; init; }
    public int Limit { get; init; } = 50;
}

public sealed record SecurityFindingPage
{
    public required IReadOnlyList<SecurityFinding> Findings { get; init; }
    public string? NextCursor { get; init; }
    // Matching findings before paging, counted up to 10,000; TotalCapped when more match.
    public required int Total { get; init; }
    public required bool TotalCapped { get; init; }
}

// FindingId is unique within its repository. Version is the matched installed version, requirement or tag.
public sealed record SecurityFinding
{
    public required string FindingId { get; init; }
    public required string Repository { get; init; }
    public required SecurityAdvisoryHeading Advisory { get; init; }
    public required DependencyEcosystem Ecosystem { get; init; }
    public required string Package { get; init; }
    public required SecurityFindingOrigin Origin { get; init; }
    public required string Version { get; init; }
    public required string ManifestPath { get; init; }
    public bool? Direct { get; init; }
    public required SecuritySeverity Severity { get; init; }
    public required IReadOnlyList<string> FixedVersions { get; init; }
    public required SecurityFindingState State { get; init; }
    public required DateTimeOffset FirstDetectedAt { get; init; }
}

public sealed record SecurityAdvisoryHeading
{
    public required string AdvisoryId { get; init; }
    public string? Title { get; init; }
    public required SecuritySeverity Severity { get; init; }
    public required SecurityClassification Classification { get; init; }
}
