namespace Corfedo.Channel.Api;

// Advisories by ID, alias prefix or title; AffectedOnly keeps those with findings in the caller's repositories. Advisory content is public
// reference data; affected counts cover repositories the caller has security read on. Under a package filter, AffectedOnly and affected
// counts cover only that package's findings.
public sealed record ListAdvisories
{
    public string? Query { get; init; }
    public IReadOnlyList<SecuritySeverity> Severities { get; init; } = [];
    public bool AffectedOnly { get; init; }
    public DependencyEcosystem? Ecosystem { get; init; }
    public string? Package { get; init; }
    public string? Cursor { get; init; }
    public int Limit { get; init; } = 50;
}

public sealed record AdvisoryPage
{
    public required IReadOnlyList<AdvisorySummary> Advisories { get; init; }
    public string? NextCursor { get; init; }
    // Matching advisories before paging, counted up to 10,000; TotalCapped when more match.
    public required int Total { get; init; }
    public required bool TotalCapped { get; init; }
}

public sealed record AdvisorySummary
{
    public required SecurityAdvisoryHeading Advisory { get; init; }
    public required IReadOnlyList<string> Aliases { get; init; }
    public DateTimeOffset? Published { get; init; }
    public DateTimeOffset? Modified { get; init; }
    public required int AffectedRepositories { get; init; }
    public required IReadOnlyList<AdvisoryPackage> Packages { get; init; }
}

// An affected package of an advisory record; Ecosystem is absent for ecosystems Corfedo does not analyse.
public sealed record AdvisoryPackage
{
    public required AdvisorySource Source { get; init; }
    public string? OsvEcosystem { get; init; }
    public DependencyEcosystem? Ecosystem { get; init; }
    public string? Name { get; init; }
    public required IReadOnlyList<SecurityAffectedRange> Ranges { get; init; }
    public required IReadOnlyList<string> Versions { get; init; }
    public required IReadOnlyList<string> FixedVersions { get; init; }
}
