using System.Text.Json.Serialization;

namespace Corfedo.Channel.Web;

// Browser views of the security reads and finding triage. Repository, finding and advisory group IDs and finding revisions are
// decimal strings; build IDs are omitted.

/// <summary>NotCalculated is shown as Unknown with its reason: the member publishes only CVSS v4 or v2 vectors.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserSecuritySeverity>))]
public enum BrowserSecuritySeverity { None, Low, Medium, High, Critical, NotCalculated, Unknown }
/// <summary>Resolved, otherwise Dismissed when dismissed, otherwise Open (affected) or Uncertain.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserFindingState>))]
public enum BrowserFindingState { Open, Uncertain, Dismissed, Resolved }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserFindingOrigin>))]
public enum BrowserFindingOrigin { Installed, Declared, ActionTag, DeclaredRange }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserMatchKind>))]
public enum BrowserMatchKind { ListedVersion, Range, DeclaredVersion, ActionReleaseTag, ActionMovingTag, DeclaredRange }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserUncertainReason>))]
public enum BrowserUncertainReason { InstalledVersionInvalid, AdvisoryBoundInvalid, DeclaredVersion, MovingTag, ConditionalRange }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserFindingResolution>))]
public enum BrowserFindingResolution { Build, AdvisoryChanged, AdvisoryWithdrawn, Recheck }
/// <summary>Withdrawn is a group with no active member, whatever its classification.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserSecurityClassification>))]
public enum BrowserSecurityClassification { Vulnerability, Malware, Withdrawn }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserFindingSort>))]
public enum BrowserFindingSort { Severity, Newest, Repository }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserSecurityTrendRange>))]
public enum BrowserSecurityTrendRange { Days30, Days90, Months12 }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserSecurityState>))]
public enum BrowserSecurityState { NotIndexed, Disabled, Pending, Failed, NoDependencyFiles, NotChecked, ActionsOnly, Scanned }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserSecurityCoverageKind>))]
public enum BrowserSecurityCoverageKind
{
    EvaluatedSubjects, UnsupportedPackages, UnsupportedDeclared, UnsupportedFiles, FilesNotParsed, CommitOrDigestPin,
    GitOrUrlSource, OtherRegistry, NoVersion, SymbolicReference, GitOnlyAdvisory, InvalidVersion, ManifestsWithoutLockfile,
    OwnershipNotEstablished, DeclaredRangesNotEvaluated, DeclaredRangeManifests, ActionTagNameOnly, SuffixedAdvisories,
    UnresolvedVersionProperty, CatalogAlias, ManagedOutsideCheckout, UnclassifiedConstraint, NotRecordedByLockfile, PartlyAffectedRanges
}
[JsonConverter(typeof(JsonStringEnumConverter<BrowserSecurityCoverageCategory>))]
public enum BrowserSecurityCoverageCategory { NotRead, Unsupported, NotIdentifiable, NotResolved, GrammarNotEvaluated }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserDependencyStrength>))]
public enum BrowserDependencyStrength { Strict, Minimum, Preferred }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserAdvisoryDatabase>))]
public enum BrowserAdvisoryDatabase { Ghsa, Pysec, Go, Psf, Osv, Eef, Rustsec, Hsec, Gsd, Mal }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserAdvisoryLicence>))]
public enum BrowserAdvisoryLicence { CcBy40, Cc010, Apache20 }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserAdvisoryFeedHealth>))]
public enum BrowserAdvisoryFeedHealth { Disabled, Importing, Failing, Current }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserAdvisoryRangeKind>))]
public enum BrowserAdvisoryRangeKind { Semver, Ecosystem, Git }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserAdvisoryRangeEventKind>))]
public enum BrowserAdvisoryRangeEventKind { Introduced, Fixed, LastAffected, Limit }
[JsonConverter(typeof(JsonStringEnumConverter<BrowserDismissalReason>))]
public enum BrowserDismissalReason { FalsePositive, NotUsed, RiskAccepted }
/// <summary>Yes: an open finding in a repository whose evaluation is current. No: none, and every counted repository is current.
/// Unknown: none, and some counted repositories are not current.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<BrowserAdvisoryMarker>))]
public enum BrowserAdvisoryMarker { Yes, No, Unknown }

public sealed record BrowserSecurityStateCount
{
    public required BrowserSecurityState State { get; init; }
    public required long Repositories { get; init; }
}
/// <summary>Advisory data age for the workspace's ecosystems: the oldest feed completion and the feeds that warrant a warning.</summary>
public sealed record BrowserAdvisoryFreshness
{
    public DateTimeOffset? OldestCompletedAt { get; init; }
    public required IReadOnlyList<BrowserAdvisoryFeedFreshness> Feeds { get; init; }
}
public sealed record BrowserAdvisoryFeedFreshness
{
    public required string Feed { get; init; }
    public required BrowserAdvisoryFeedHealth Health { get; init; }
    public DateTimeOffset? LastCompletedAt { get; init; }
    /// <summary>Failing, disabled, never completed, or last completed more than three hours ago.</summary>
    public required bool Warning { get; init; }
}
/// <summary>A member record's source database, licence and osv.dev record link.</summary>
public sealed record BrowserAdvisoryAttribution
{
    public required string OsvId { get; init; }
    public required BrowserAdvisoryDatabase Database { get; init; }
    public required BrowserAdvisoryLicence Licence { get; init; }
    public required string RecordUrl { get; init; }
}
/// <summary>An advisory group's identity, title and severity with the members that supplied them.</summary>
public sealed record BrowserAdvisoryHeading
{
    public required string GroupId { get; init; }
    public required string AdvisoryId { get; init; }
    public string? Title { get; init; }
    public BrowserAdvisoryAttribution? TitleSource { get; init; }
    public required BrowserSecuritySeverity Severity { get; init; }
    public BrowserAdvisoryAttribution? SeveritySource { get; init; }
    public required BrowserSecurityClassification Classification { get; init; }
}

/// <summary>Open critical findings over repositories where the caller has security read.</summary>
public sealed record BrowserCriticalFindingCount
{
    public required long OpenFindings { get; init; }
    /// <summary>
    /// The workspace's finding counts are being prepared, for a new workspace or after an upgrade; the count is 0 until they are
    /// ready.
    /// </summary>
    public required bool Preparing { get; init; }
}

/// <summary>Repository coverage states and advisory freshness over repositories where the caller has security read, as on the overview.</summary>
public sealed record BrowserSecurityOverviewCoverage
{
    public required IReadOnlyList<BrowserSecurityStateCount> Coverage { get; init; }
    public required BrowserAdvisoryFreshness Freshness { get; init; }
}

public sealed record BrowserSecurityOverview
{
    public required long OpenFindings { get; init; }
    public required long UncertainFindings { get; init; }
    public required long AffectedRepositories { get; init; }
    public required long CriticalFindings { get; init; }
    public required IReadOnlyList<BrowserSecurityStateCount> Coverage { get; init; }
    public required long CleanRepositories { get; init; }
    public required BrowserAdvisoryFreshness Freshness { get; init; }
    public required IReadOnlyList<BrowserSecurityAttentionGroup> NeedsAttention { get; init; }
    public required IReadOnlyList<BrowserSecurityRepositoryCount> MostAffectedRepositories { get; init; }
    public required IReadOnlyList<BrowserSecurityRecentAdvisory> RecentAdvisories { get; init; }
    /// <summary>Open findings per displayed severity, Critical to Unknown, without empty bands; they add up to the open findings.</summary>
    public required IReadOnlyList<BrowserSecuritySeverityCount> Severities { get; init; }
    public required BrowserSecurityDirectnessCounts Directness { get; init; }
    /// <summary>Distinct packages with an open or uncertain finding of a malware advisory.</summary>
    public required long MalwarePackages { get; init; }
    public required IReadOnlyList<BrowserSecurityUpgradeCandidate> UpgradeCandidates { get; init; }
    /// <summary>Package versions of open findings whose upgrade candidates are not evaluated yet; they have no row.</summary>
    public required long UpgradeCandidatesPending { get; init; }
    /// <summary>
    /// The workspace's finding counts are being prepared, for a new workspace or after an upgrade: counts, rankings and upgrade
    /// candidates are empty until they are ready; coverage and freshness are current.
    /// </summary>
    public required bool Preparing { get; init; }
}
/// <summary>
/// A package version with open findings and the published fixed version that addresses the most of them. Advisory data
/// only: not a verified compatible or available upgrade.
/// </summary>
public sealed record BrowserSecurityUpgradeCandidate
{
    public required BrowserDependencyEcosystem Ecosystem { get; init; }
    /// <summary>The package's canonical name, which package pages and findings filters take.</summary>
    public required string CanonicalName { get; init; }
    public required string PackageName { get; init; }
    /// <summary>The installed version, or the declared version when <see cref="Declared"/>.</summary>
    public required string Version { get; init; }
    public required bool Declared { get; init; }
    public required string Candidate { get; init; }
    /// <summary>The most severe addressed finding.</summary>
    public required BrowserSecuritySeverity Severity { get; init; }
    public required long AddressedFindings { get; init; }
    public required long OpenFindings { get; init; }
    /// <summary>Advisories that still affect the candidate, or may.</summary>
    public required long RemainingAdvisories { get; init; }
}
public sealed record BrowserSecuritySeverityCount
{
    public required BrowserSecuritySeverity Severity { get; init; }
    public required long Findings { get; init; }
}
/// <summary>Open findings by directness; Unknown when no instance states it.</summary>
public sealed record BrowserSecurityDirectnessCounts
{
    public required long Direct { get; init; }
    public required long Transitive { get; init; }
    public required long Unknown { get; init; }
}
/// <summary>Weekly open findings, Monday to Sunday in UTC, from the first week of the range to the current, incomplete week.</summary>
public sealed record BrowserSecurityTrend
{
    public required IReadOnlyList<BrowserSecurityTrendWeek> Weeks { get; init; }
    /// <summary>Whether any finding of the readable repositories ever changed state, in the range or before it.</summary>
    public required bool HasHistory { get; init; }
}
/// <summary>
/// One week: open findings at its end (now for the current week) and the changes into and out of open. The previous week's
/// open count plus New, FirstScan, Redetected and Reopened, minus Resolved, AdvisoryResolved and Dismissed, plus Other is Open.
/// </summary>
public sealed record BrowserSecurityTrendWeek
{
    public required DateTimeOffset Start { get; init; }
    public required bool Complete { get; init; }
    public required long Open { get; init; }
    /// <summary>Detected by a new build's evaluation or an advisory pass, after the repository's first evaluation.</summary>
    public required long New { get; init; }
    public required long FirstScan { get; init; }
    /// <summary>Resolved by a new build.</summary>
    public required long Resolved { get; init; }
    /// <summary>Resolved by an advisory change or withdrawal.</summary>
    public required long AdvisoryResolved { get; init; }
    public required long Dismissed { get; init; }
    public required long Reopened { get; init; }
    public required long Redetected { get; init; }
    /// <summary>Certainty changes, splits, merges and re-checks (evaluations of the same code), signed.</summary>
    public required long Other { get; init; }
}
/// <summary>Open findings of one advisory group and package version.</summary>
public sealed record BrowserSecurityAttentionGroup
{
    public required BrowserAdvisoryHeading Advisory { get; init; }
    public required BrowserDependencyEcosystem Ecosystem { get; init; }
    public required string PackageName { get; init; }
    public required string Subject { get; init; }
    public required BrowserSecuritySeverity Severity { get; init; }
    public required IReadOnlyList<string> FixedVersions { get; init; }
    public required long Repositories { get; init; }
    public required long Findings { get; init; }
}
public sealed record BrowserSecurityRepositoryCount
{
    public required string RepositoryId { get; init; }
    public required string Name { get; init; }
    public required long OpenFindings { get; init; }
    public required IReadOnlyList<BrowserSecuritySeverityCount> Severities { get; init; }
}
public sealed record BrowserSecurityRecentAdvisory
{
    public required BrowserAdvisoryHeading Advisory { get; init; }
    public DateTimeOffset? Published { get; init; }
    public required long OpenFindings { get; init; }
}

public sealed record BrowserSecurityFinding
{
    public required string FindingId { get; init; }
    public required string RepositoryId { get; init; }
    public required string RepositoryName { get; init; }
    public required BrowserAdvisoryHeading Advisory { get; init; }
    public required BrowserDependencyEcosystem Ecosystem { get; init; }
    public required string PackageName { get; init; }
    public required BrowserFindingOrigin Origin { get; init; }
    /// <summary>The installed or declared version, the declared constraint or the GitHub Actions ref.</summary>
    public required string Subject { get; init; }
    public required string ManifestPath { get; init; }
    /// <summary>True when any instance is direct; null when no instance states it.</summary>
    public bool? IsDirect { get; init; }
    public required BrowserSecuritySeverity Severity { get; init; }
    public required IReadOnlyList<string> FixedVersions { get; init; }
    public required BrowserFindingState State { get; init; }
    public required DateTimeOffset FirstDetectedAt { get; init; }
    public required string Revision { get; init; }
}
public sealed record BrowserSecurityFindingPage
{
    public required IReadOnlyList<BrowserSecurityFinding> Findings { get; init; }
    public string? NextCursor { get; init; }
    /// <summary>Matching rows before paging, counted up to 10,000; <c>totalCapped</c> when more match.</summary>
    public required long Total { get; init; }
    public required bool TotalCapped { get; init; }
}
public sealed record BrowserRepositorySecurityFindingPage
{
    public required IReadOnlyList<BrowserSecurityFinding> Findings { get; init; }
    public string? NextCursor { get; init; }
    /// <summary>Matching rows before paging, counted up to 10,000; <c>totalCapped</c> when more match.</summary>
    public required long Total { get; init; }
    public required bool TotalCapped { get; init; }
    public required BrowserRepositorySecurityCoverage Coverage { get; init; }
}
/// <summary>A repository's security state, the time of its last full evaluation and the coverage details of that build.</summary>
public sealed record BrowserRepositorySecurityCoverage
{
    public required BrowserSecurityState State { get; init; }
    public DateTimeOffset? EvaluatedAt { get; init; }
    /// <summary>Scanned or ActionsOnly with a coverage detail other than evaluated subjects.</summary>
    public required bool Partial { get; init; }
    /// <summary>Open findings: affected, neither resolved nor dismissed.</summary>
    public required long OpenFindings { get; init; }
    /// <summary>Uncertain findings: the version could not be decided, neither resolved nor dismissed.</summary>
    public required long UncertainFindings { get; init; }
    public required IReadOnlyList<BrowserSecurityCoverageCount> Details { get; init; }
    public required BrowserAdvisoryFreshness Freshness { get; init; }
}
public sealed record BrowserSecurityCoverageCount
{
    public required BrowserDependencyEcosystem Ecosystem { get; init; }
    public required BrowserSecurityCoverageKind Kind { get; init; }
    public required long Count { get; init; }
    /// <summary>Null for evaluated subjects; the UI words a kind without its own text by its category.</summary>
    public BrowserSecurityCoverageCategory? Category { get; init; }
}

/// <summary>One finding with its match, ranges, instances, evidenced path, dismissal and the advisory's other findings in the repository.</summary>
public sealed record BrowserSecurityFindingDetail
{
    public required BrowserSecurityFinding Finding { get; init; }
    public required BrowserMatchKind MatchKind { get; init; }
    public BrowserUncertainReason? UncertainReason { get; init; }
    public BrowserFindingResolution? Resolution { get; init; }
    /// <summary>Whether the build of the finding's last sighting is still serving.</summary>
    public required bool LastSeenBuildServing { get; init; }
    public required DateTimeOffset LastSeenAt { get; init; }
    public required IReadOnlyList<BrowserSecurityMatchedEntry> Matches { get; init; }
    /// <summary>Instances in the serving build; empty when the last-seen build no longer serves.</summary>
    public required IReadOnlyList<BrowserFindingInstance> Instances { get; init; }
    /// <summary>Null when no evidenced path exists.</summary>
    public BrowserEvidencedPath? Path { get; init; }
    public BrowserFindingDismissal? Dismissal { get; init; }
    public required IReadOnlyList<BrowserSecurityFinding> RelatedFindings { get; init; }
    public DateTimeOffset? AdvisoryModified { get; init; }
    /// <summary>The caller may open the manifest in the code browser.</summary>
    public required bool CodeReadable { get; init; }
    public DateTimeOffset? EvaluatedAt { get; init; }
    public required BrowserSecurityState CoverageState { get; init; }
    public DateTimeOffset? ResolvedAt { get; init; }
    /// <summary>The commit the evidence files are read at; null when not recorded.</summary>
    public string? EvidenceCommit { get; init; }
    /// <summary>Where the dependency is declared; for a transitive dependency, its direct dependency's declarations (<c>IntroducesTransitive</c>).</summary>
    public required IReadOnlyList<BrowserFindingDeclaration> Declarations { get; init; }
}
public sealed record BrowserFindingDeclaration
{
    public required string Path { get; init; }
    public required string Name { get; init; }
    /// <summary>The constraint as written in <c>Path</c>.</summary>
    public required string Constraint { get; init; }
    public required bool IntroducesTransitive { get; init; }
    public required BrowserDependencySpecification Specification { get; init; }
}
/// <summary>
/// What a declaration states beyond its written constraint: its strength, the constraint another file supplies when its own is
/// empty or a property reference, and the condition the file states for it as written (null when it states none).
/// </summary>
public sealed record BrowserDependencySpecification
{
    public BrowserDependencyStrength? Strength { get; init; }
    public BrowserDependencySupplied? Supplied { get; init; }
    public string? Condition { get; init; }
}
public sealed record BrowserDependencySupplied
{
    public required string Value { get; init; }
    public required string Path { get; init; }
    public string? Property { get; init; }
}
public sealed record BrowserSecurityMatchedEntry
{
    public required BrowserAdvisoryAttribution Source { get; init; }
    public required int AffectedOrdinal { get; init; }
    public required BrowserMatchKind MatchKind { get; init; }
    public BrowserAdvisoryRangeKind? RangeKind { get; init; }
    public required IReadOnlyList<BrowserAffectedRange> Ranges { get; init; }
    public required IReadOnlyList<string> FixedVersions { get; init; }
}
public sealed record BrowserAffectedRange
{
    public required BrowserAdvisoryRangeKind Kind { get; init; }
    public required IReadOnlyList<BrowserAdvisoryRangeEvent> Events { get; init; }
}
public sealed record BrowserAdvisoryRangeEvent
{
    public required BrowserAdvisoryRangeEventKind Kind { get; init; }
    public required string Value { get; init; }
}
public sealed record BrowserFindingInstance
{
    public required string Path { get; init; }
    public string? Location { get; init; }
    public bool? IsDirect { get; init; }
    public required string Version { get; init; }
}
/// <summary>The shortest evidenced chain from the manifest root to an instance and the number of other chains of that length.</summary>
public sealed record BrowserEvidencedPath
{
    public required IReadOnlyList<BrowserEvidencedPathStep> Steps { get; init; }
    public required long OtherPaths { get; init; }
}
public sealed record BrowserEvidencedPathStep
{
    public required string Name { get; init; }
    public required string Version { get; init; }
}
public sealed record BrowserFindingDismissal
{
    public required BrowserDismissalReason Reason { get; init; }
    public string? Comment { get; init; }
    public required DateTimeOffset DismissedAt { get; init; }
    /// <summary>The dismissing actor's tenant directory name; null when unnamed or no longer a member.</summary>
    public string? DismissedByName { get; init; }
}

/// <summary>Dismisses an open or uncertain finding at its expected revision until it resolves.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserFindingDismiss
{
    public required BrowserDismissalReason Reason { get; init; }
    public string? Comment { get; init; }
    public required string ExpectedRevision { get; init; }
}
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BrowserFindingReopen
{
    public required string ExpectedRevision { get; init; }
}
/// <summary>The finding's new revision after a dismissal or reopen.</summary>
public sealed record BrowserFindingTriaged
{
    public required string FindingId { get; init; }
    public required string Revision { get; init; }
}

public sealed record BrowserAdvisoryPage
{
    public required IReadOnlyList<BrowserAdvisoryRow> Advisories { get; init; }
    /// <summary>The cursor of the next page; null on the last page.</summary>
    public string? NextCursor { get; init; }
    /// <summary>Matching rows before paging, counted up to 10,000; <c>totalCapped</c> when more match.</summary>
    public required long Total { get; init; }
    public required bool TotalCapped { get; init; }
}
public sealed record BrowserAdvisoryRow
{
    public required BrowserAdvisoryHeading Advisory { get; init; }
    /// <summary>Member record IDs and aliases other than the display ID.</summary>
    public required IReadOnlyList<string> Aliases { get; init; }
    public DateTimeOffset? Published { get; init; }
    public DateTimeOffset? Modified { get; init; }
    public required long AffectedRepositories { get; init; }
    /// <summary>Under a package filter, the affected entries of active members for that package; otherwise empty.</summary>
    public required IReadOnlyList<BrowserAffectedPackage> PackageEntries { get; init; }
}
public sealed record BrowserAdvisoryCompletions
{
    public required IReadOnlyList<BrowserAdvisorySuggestion> Suggestions { get; init; }
    public required bool HasMore { get; init; }
    /// <summary>The repositories the marker counts whose evaluation is not current, per security state.</summary>
    public required IReadOnlyList<BrowserSecurityStateCount> NotCurrent { get; init; }
}
public sealed record BrowserAdvisorySuggestion
{
    public required string DisplayId { get; init; }
    /// <summary>The member token that matched when it differs from the display ID.</summary>
    public string? MatchedToken { get; init; }
    public string? Title { get; init; }
    public BrowserAdvisoryMarker? Marker { get; init; }
}

/// <summary>One advisory group with its members, affected packages, weaknesses and unresolved findings in visible repositories.</summary>
public sealed record BrowserAdvisory
{
    public required BrowserAdvisoryHeading Advisory { get; init; }
    public required IReadOnlyList<string> Aliases { get; init; }
    public required IReadOnlyList<BrowserAdvisoryMember> Members { get; init; }
    /// <summary>The CVSS v3 score and vector of the severity member.</summary>
    public decimal? CvssV3Score { get; init; }
    public string? CvssV3Vector { get; init; }
    /// <summary>The publisher severity when it differs from the CVSS rating.</summary>
    public BrowserSecuritySeverity? PublisherSeverity { get; init; }
    public required IReadOnlyList<BrowserAffectedPackage> AffectedPackages { get; init; }
    /// <summary>Unresolved findings by repository; at most 1,000 findings, with AffectedTruncated set beyond that.</summary>
    public required IReadOnlyList<BrowserRepositoryFindings> AffectedInWorkspace { get; init; }
    public required bool AffectedTruncated { get; init; }
    public required IReadOnlyList<BrowserWeakness> Weaknesses { get; init; }
    /// <summary>The imported CWE list release, for attribution; null before the first import.</summary>
    public BrowserWeaknessCatalogue? WeaknessCatalogue { get; init; }
}
public sealed record BrowserAdvisoryMember
{
    public required BrowserAdvisoryAttribution Source { get; init; }
    public string? Summary { get; init; }
    public string? Details { get; init; }
    public DateTimeOffset? Published { get; init; }
    public required DateTimeOffset Modified { get; init; }
    public DateTimeOffset? Withdrawn { get; init; }
    /// <summary>Withdrawn and unlisted members are shown but do not match.</summary>
    public required bool Active { get; init; }
    public required BrowserSecuritySeverity Severity { get; init; }
    public required IReadOnlyList<string> Cwes { get; init; }
    public required IReadOnlyList<BrowserAdvisoryReference> References { get; init; }
    public required IReadOnlyList<BrowserSeverityVector> Vectors { get; init; }
}
public sealed record BrowserSeverityVector
{
    /// <summary>CVSS_V2, CVSS_V3, CVSS_V4, Ubuntu or the published type text.</summary>
    public required string Type { get; init; }
    public required string Score { get; init; }
}
public sealed record BrowserAdvisoryReference
{
    public required string Type { get; init; }
    public required string Url { get; init; }
}
public sealed record BrowserAffectedPackage
{
    public required BrowserAdvisoryAttribution Source { get; init; }
    public required int AffectedOrdinal { get; init; }
    /// <summary>The OSV ecosystem as published; Ecosystem is null when the platform has no mapping for it.</summary>
    public string? OsvEcosystem { get; init; }
    public BrowserDependencyEcosystem? Ecosystem { get; init; }
    public string? Name { get; init; }
    public required IReadOnlyList<BrowserAffectedRange> Ranges { get; init; }
    public required IReadOnlyList<string> Versions { get; init; }
    public required IReadOnlyList<string> FixedVersions { get; init; }
}
public sealed record BrowserRepositoryFindings
{
    public required string RepositoryId { get; init; }
    public required string Name { get; init; }
    public required IReadOnlyList<BrowserSecurityFinding> Findings { get; init; }
}
/// <summary>A CWE named by an advisory; name and summary are null when the imported CWE list lacks it.</summary>
public sealed record BrowserWeakness
{
    public required string CweId { get; init; }
    public string? Name { get; init; }
    public string? Summary { get; init; }
}
public sealed record BrowserWeaknessCatalogue
{
    public required string Version { get; init; }
    public required DateTimeOffset Released { get; init; }
}

/// <summary>Findings of one package per version and state, with the advisories of each version's unresolved findings.</summary>
public sealed record BrowserPackageFindings
{
    public required IReadOnlyList<BrowserPackageVersionFindings> Versions { get; init; }
    /// <summary>Advisories with unresolved findings of any version, by severity, then repositories.</summary>
    public required IReadOnlyList<BrowserPackageAffectingAdvisory> Advisories { get; init; }
}
public sealed record BrowserPackageVersionFindings
{
    public required BrowserFindingOrigin Origin { get; init; }
    public required string Subject { get; init; }
    public required long Open { get; init; }
    public required long Uncertain { get; init; }
    public required long Dismissed { get; init; }
    public required long Resolved { get; init; }
    public required long Repositories { get; init; }
    public required IReadOnlyList<BrowserPackageAdvisory> Advisories { get; init; }
    /// <summary>The published fixed version that addresses the most open findings of the version; null without one or while pending.</summary>
    public BrowserPackageUpgrade? Upgrade { get; init; }
    /// <summary>The version's upgrade candidates are not evaluated yet.</summary>
    public required bool UpgradePending { get; init; }
}
public sealed record BrowserPackageUpgrade
{
    public required string Candidate { get; init; }
    public required long AddressedFindings { get; init; }
    public required long OpenFindings { get; init; }
    /// <summary>Advisories that still affect the candidate, or may.</summary>
    public required long RemainingAdvisories { get; init; }
}
public sealed record BrowserPackageAffectingAdvisory
{
    public required BrowserAdvisoryHeading Advisory { get; init; }
    /// <summary>The finding origins and subjects, installed first, then by subject.</summary>
    public required IReadOnlyList<BrowserPackageVersionKey> Versions { get; init; }
    /// <summary>Distinct repositories with an unresolved finding of the advisory for this package.</summary>
    public required long Repositories { get; init; }
    public required long Open { get; init; }
    public required long Uncertain { get; init; }
    public required long Dismissed { get; init; }
}
public sealed record BrowserPackageVersionKey
{
    public required BrowserFindingOrigin Origin { get; init; }
    public required string Subject { get; init; }
}
public sealed record BrowserPackageAdvisory
{
    public required BrowserAdvisoryHeading Advisory { get; init; }
    public required IReadOnlyList<string> FixedVersions { get; init; }
    public required long Open { get; init; }
    public required long Uncertain { get; init; }
    public required long Dismissed { get; init; }
}
