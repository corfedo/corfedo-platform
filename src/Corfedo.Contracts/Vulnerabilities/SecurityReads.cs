using Corfedo.Contracts.Authorization;
using System.Text.Json.Serialization;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using MessagePack;

namespace Corfedo.Contracts.Vulnerabilities;

// Severity bands of advisories and findings. NotCalculated is shown as Unknown with its reason (a CVSS v4 or v2 vector only).
public enum SecuritySeverity { None, Low, Medium, High, Critical, NotCalculated, Unknown }
// Displayed finding state: Resolved, otherwise Dismissed when dismissed, otherwise Open (affected) or Uncertain.
public enum SecurityFindingState { Open, Uncertain, Dismissed, Resolved }
public enum SecurityFindingOrigin { Installed, Declared, ActionTag, DeclaredRange }
public enum SecurityMatchKind { ListedVersion, Range, DeclaredVersion, ActionReleaseTag, ActionMovingTag, DeclaredRange }
// DeclaredVersion: a declared version is affected, but no lockfile records the version the build uses and something outside the
// declaration can change it. ConditionalRange: every version a declared range admits is affected, but the declaration is
// conditional or its range is supplied from elsewhere.
public enum SecurityUncertainReason { InstalledVersionInvalid, AdvisoryBoundInvalid, DeclaredVersion, MovingTag, ConditionalRange }
public enum SecurityResolution { Build, AdvisoryChanged, AdvisoryWithdrawn, Recheck }
// Withdrawn is a group with no active member, whatever its classification.
public enum SecurityClassification { Vulnerability, Malware, Withdrawn }
public enum SecurityFindingSort { Severity, Newest, Repository }
// The states after Failed come from a current evaluation: no dependency files in the build; files without any evaluated
// subject; evaluated GitHub Actions references only; evaluated packages.
public enum RepositorySecurityState { NotIndexed, Disabled, Pending, Failed, NoDependencyFiles, NotChecked, ActionsOnly, Scanned }
public enum SecurityCoverageKind
{
    EvaluatedSubjects, UnsupportedPackages, UnsupportedDeclared, UnsupportedFiles, FilesNotParsed, CommitOrDigestPin,
    GitOrUrlSource, OtherRegistry, NoVersion, SymbolicReference, GitOnlyAdvisory, InvalidVersion, ManifestsWithoutLockfile,
    OwnershipNotEstablished, DeclaredRangesNotEvaluated, DeclaredRangeManifests, ActionTagNameOnly, SuffixedAdvisories,
    UnresolvedVersionProperty, CatalogAlias, ManagedOutsideCheckout, UnclassifiedConstraint, NotRecordedByLockfile, PartlyAffectedRanges
}
// What a coverage gap means: NotRead, dependency files that could not be parsed; Unsupported, an ecosystem, file, registry or
// advisory form that is not matched; NotIdentifiable, evidence that names no release version; NotResolved, a version that is not
// known without more resolution (properties, managed versions, lockfile ownership, a moving tag); GrammarNotEvaluated, a declared
// constraint whose grammar is not evaluated.
public enum SecurityCoverageCategory { NotRead, Unsupported, NotIdentifiable, NotResolved, GrammarNotEvaluated }
public enum AdvisorySourceDatabase { Ghsa, Pysec, Go, Psf, Osv, Eef, Rustsec, Hsec, Gsd, Mal }
public enum AdvisorySourceLicence { CcBy40, Cc010, Apache20 }
public enum AdvisoryFeedHealth { Disabled, Importing, Failing, Current }
public enum AdvisoryRangeKind { Semver, Ecosystem, Git }
public enum AdvisoryRangeEventKind { Introduced, Fixed, LastAffected, Limit }

/// <summary>
/// The workspace security overview over repositories where the caller has SecurityRead: finding and repository counts,
/// open findings by severity and directness, malware packages, upgrade candidates, coverage states, advisory freshness, the groups that need
/// attention, the most affected repositories with their counts per severity and recently published advisories with open
/// findings.
/// </summary>
[Operation("security.overview.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepositories(RepositoryPermissions.SecurityRead)]
[MessagePackObject]
public sealed record GetSecurityOverviewRequest : IOperation<GetSecurityOverviewResponse> { }

[MessagePackObject]
public sealed record GetSecurityOverviewResponse
{
    [Key(0)] public required long OpenFindings { get; init; }
    [Key(1)] public required long UncertainFindings { get; init; }
    // Repositories with at least one open finding.
    [Key(2)] public required long AffectedRepositories { get; init; }
    [Key(3)] public required long CriticalFindings { get; init; }
    [Key(4)] public required IReadOnlyList<RepositorySecurityStateCount> Coverage { get; init; }
    // Scanned repositories with no open or uncertain finding.
    [Key(5)] public required long CleanRepositories { get; init; }
    [Key(6)] public required AdvisoryFreshness Freshness { get; init; }
    [Key(7)] public required IReadOnlyList<SecurityAttentionGroup> NeedsAttention { get; init; }
    [Key(8)] public required IReadOnlyList<SecurityRepositoryCount> MostAffectedRepositories { get; init; }
    [Key(9)] public required IReadOnlyList<SecurityRecentAdvisory> RecentAdvisories { get; init; }
    // Open findings per displayed severity, Critical to Unknown, without empty bands; they add up to OpenFindings.
    [Key(10)] public required IReadOnlyList<SecuritySeverityCount> Severities { get; init; }
    [Key(11)] public required SecurityDirectnessCounts Directness { get; init; }
    // Distinct packages (ecosystem and canonical name) with an open or uncertain finding of a malware advisory.
    [Key(12)] public required long MalwarePackages { get; init; }
    [Key(13)] public required IReadOnlyList<SecurityUpgradeCandidate> UpgradeCandidates { get; init; }
    // Package versions of open findings whose upgrade candidates are not evaluated yet; they have no row.
    [Key(14)] public required long UpgradeCandidatesPending { get; init; }
    // The workspace's finding counts are being prepared, for a new workspace or after an upgrade: counts, rankings and upgrade
    // candidates are empty until they are ready; coverage and freshness are current.
    [Key(15)] public required bool Preparing { get; init; }
}

/// <summary>
/// A package version with open findings and the published fixed version that addresses the most of them, evaluated
/// against every active advisory of the package. Addressed findings would have no finding at the candidate; remaining
/// advisories still affect it, or may. Advisory data only: not a verified compatible or available upgrade.
/// </summary>
[MessagePackObject]
public sealed record SecurityUpgradeCandidate
{
    [Key(0)] public required DependencyEcosystem Ecosystem { get; init; }
    [Key(1)] public required string PackageName { get; init; }
    // The installed version, or the declared version when no finding of it is installed.
    [Key(2)] public required string Version { get; init; }
    [Key(3)] public required bool Declared { get; init; }
    [Key(4)] public required string Candidate { get; init; }
    // The most severe addressed finding.
    [Key(5)] public required SecuritySeverity Severity { get; init; }
    [Key(6)] public required long AddressedFindings { get; init; }
    [Key(7)] public required long OpenFindings { get; init; }
    [Key(8)] public required long RemainingAdvisories { get; init; }
    [Key(9)] public required string CanonicalName { get; init; }
}

/// <summary>Findings of one displayed severity: NotCalculated counts as Unknown.</summary>
[MessagePackObject]
public sealed record SecuritySeverityCount
{
    [Key(0)] public required SecuritySeverity Severity { get; init; }
    [Key(1)] public required long Findings { get; init; }
}

/// <summary>Open findings by directness; Unknown when no instance states it. They add up to the open findings.</summary>
[MessagePackObject]
public sealed record SecurityDirectnessCounts
{
    [Key(0)] public required long Direct { get; init; }
    [Key(1)] public required long Transitive { get; init; }
    [Key(2)] public required long Unknown { get; init; }
}

public enum SecurityTrendRange { Days30, Days90, Months12 }

/// <summary>
/// Weekly open findings over repositories where the caller has SecurityRead, from finding state transitions. Weeks run
/// Monday to Sunday in UTC, from the week holding the range's first day to the current week, which is incomplete. History
/// covers the repositories readable now, from each repository's first scan.
/// </summary>
[Operation("security.overview.trend", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepositories(RepositoryPermissions.SecurityRead)]
[MessagePackObject]
public sealed record GetSecurityTrendRequest : IOperation<GetSecurityTrendResponse>
{
    [Key(0)] public SecurityTrendRange Range { get; init; } = SecurityTrendRange.Days90;
}

[MessagePackObject]
public sealed record GetSecurityTrendResponse
{
    [Key(0)] public required IReadOnlyList<SecurityTrendWeek> Weeks { get; init; }
    // Whether any finding of the readable repositories ever changed state, in the range or before it.
    [Key(1)] public required bool HasHistory { get; init; }
}

/// <summary>
/// One week of open findings: the count at the week's end (now for the current week) and the changes into and out of open
/// by cause. They reconcile: the previous open count plus New, FirstScan, Redetected and Reopened, minus Resolved,
/// AdvisoryResolved and Dismissed, plus Other (certainty changes, splits, merges and re-checks, signed) is Open.
/// Re-checks are full evaluations of the same build or with another matcher version, not a change of the code.
/// </summary>
[MessagePackObject]
public sealed record SecurityTrendWeek
{
    [Key(0)] public required DateTimeOffset Start { get; init; }
    [Key(1)] public required bool Complete { get; init; }
    [Key(2)] public required long Open { get; init; }
    // Detected by a new build's evaluation or an advisory pass, after the repository's first evaluation.
    [Key(3)] public required long New { get; init; }
    [Key(4)] public required long FirstScan { get; init; }
    // Resolved by a new build.
    [Key(5)] public required long Resolved { get; init; }
    // Resolved by an advisory change or withdrawal.
    [Key(6)] public required long AdvisoryResolved { get; init; }
    [Key(7)] public required long Dismissed { get; init; }
    [Key(8)] public required long Reopened { get; init; }
    [Key(9)] public required long Redetected { get; init; }
    [Key(10)] public required long Other { get; init; }
}

/// <summary>
/// The overview's coverage states and advisory freshness over repositories where the caller has SecurityRead, for pages
/// that state coverage without the rest of the overview.
/// </summary>
[Operation("security.overview.coverage", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepositories(RepositoryPermissions.SecurityRead)]
[MessagePackObject]
public sealed record GetSecurityOverviewCoverageRequest : IOperation<GetSecurityOverviewCoverageResponse> { }

[MessagePackObject]
public sealed record GetSecurityOverviewCoverageResponse
{
    [Key(0)] public required IReadOnlyList<RepositorySecurityStateCount> Coverage { get; init; }
    [Key(1)] public required AdvisoryFreshness Freshness { get; init; }
}

/// <summary>
/// Open critical findings over repositories where the caller has SecurityRead, counted as the overview's CriticalFindings: affected,
/// not dismissed, critical severity.
/// </summary>
[Operation("security.critical_findings.count", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepositories(RepositoryPermissions.SecurityRead)]
[MessagePackObject]
public sealed record CountCriticalFindingsRequest : IOperation<CountCriticalFindingsResponse> { }

[MessagePackObject]
public sealed record CountCriticalFindingsResponse
{
    [Key(0)] public required long OpenFindings { get; init; }
    // The workspace's finding counts are being prepared, for a new workspace or after an upgrade; OpenFindings is 0 until they
    // are ready.
    [Key(1)] public required bool Preparing { get; init; }
}

[MessagePackObject]
public sealed record RepositorySecurityStateCount
{
    [Key(0)] public required RepositorySecurityState State { get; init; }
    [Key(1)] public required long Repositories { get; init; }
}

/// <summary>
/// Advisory data age for the ecosystems found in the workspace: the oldest completion of their feeds and the feeds that
/// warrant a warning (failing, disabled, never completed, or completed more than three hours ago).
/// </summary>
[MessagePackObject]
public sealed record AdvisoryFreshness
{
    [Key(0)] public DateTimeOffset? OldestCompletedAt { get; init; }
    [Key(1)] public required IReadOnlyList<AdvisoryFeedFreshness> Feeds { get; init; }
}

[MessagePackObject]
public sealed record AdvisoryFeedFreshness
{
    [Key(0)] public required string Feed { get; init; }
    [Key(1)] public required AdvisoryFeedHealth Health { get; init; }
    [Key(2)] public DateTimeOffset? LastCompletedAt { get; init; }
    // Failing, disabled, never completed, or last completed more than three hours ago.
    [Key(3)] public required bool Warning { get; init; }
}

/// <summary>Open findings of one advisory group and package version, with the repositories they affect.</summary>
[MessagePackObject]
public sealed record SecurityAttentionGroup
{
    [Key(0)] public required SecurityAdvisoryHeading Advisory { get; init; }
    [Key(1)] public required DependencyEcosystem Ecosystem { get; init; }
    [Key(2)] public required string PackageName { get; init; }
    [Key(3)] public required string Subject { get; init; }
    [Key(4)] public required SecuritySeverity Severity { get; init; }
    // Fixed versions stated by the matched entries; empty when no active member states one.
    [Key(5)] public required IReadOnlyList<string> FixedVersions { get; init; }
    [Key(6)] public required long Repositories { get; init; }
    [Key(7)] public required long Findings { get; init; }
}

[MessagePackObject]
public sealed record SecurityRepositoryCount
{
    [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required long OpenFindings { get; init; }
    [Key(3)] public required IReadOnlyList<SecuritySeverityCount> Severities { get; init; }
}

[MessagePackObject]
public sealed record SecurityRecentAdvisory
{
    [Key(0)] public required SecurityAdvisoryHeading Advisory { get; init; }
    [Key(1)] public DateTimeOffset? Published { get; init; }
    [Key(2)] public required long OpenFindings { get; init; }
}

/// <summary>
/// An advisory group's identity, title and severity, with the member records that supplied the title and severity. A
/// member's attribution names its source database, licence and record link, received via OSV.
/// </summary>
[MessagePackObject]
public sealed record SecurityAdvisoryHeading
{
    [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long GroupId { get; init; }
    [Key(1)] public required string AdvisoryId { get; init; }
    [Key(2)] public string? Title { get; init; }
    [Key(3)] public AdvisoryAttribution? TitleSource { get; init; }
    [Key(4)] public required SecuritySeverity Severity { get; init; }
    [Key(5)] public AdvisoryAttribution? SeveritySource { get; init; }
    [Key(6)] public required SecurityClassification Classification { get; init; }
}

[MessagePackObject]
public sealed record AdvisoryAttribution
{
    [Key(0)] public required string OsvId { get; init; }
    [Key(1)] public required AdvisorySourceDatabase Database { get; init; }
    [Key(2)] public required AdvisorySourceLicence Licence { get; init; }
    // The record on osv.dev, through which every source is received.
    [Key(3)] public required string RecordUrl { get; init; }
}

/// <summary>Filters shared by the findings queue and the repository findings.</summary>
[MessagePackObject]
public sealed record SecurityFindingFilter
{
    // Empty means every state.
    [Key(0)] public IReadOnlyList<SecurityFindingState> States { get; init; } = [];
    [Key(1)] public IReadOnlyList<SecuritySeverity> Severities { get; init; } = [];
    [Key(2)] public IReadOnlyList<SecurityClassification> Classifications { get; init; } = [];
    [Key(3)] public DependencyEcosystem? Ecosystem { get; init; }
    // A package name, canonicalized by the ecosystem's advisory naming rule; requires Ecosystem.
    [Key(4)] public string? Package { get; init; }
    // Any member record ID or alias of the advisory group.
    [Key(5)] public string? Advisory { get; init; }
    // Free text of at least three characters after trimming (trigram indexes serve no shorter text): a substring of the
    // manifest path or package name, a prefix of the version, constraint or ref, a substring of a repository name, or an
    // advisory member token prefix or title substring.
    [Key(6)] public string? Query { get; init; }
    // The exact installed version, declared constraint or action ref; requires Package.
    [Key(7)] public string? Version { get; init; }
    // An upgrade candidate of Version: the open installed or declared findings of the package version that the candidate
    // addresses, selected with the stored evaluation that counts them for the upgrade candidates. Requires Version.
    [Key(8)] public string? Upgrade { get; init; }

    public void Validate()
    {
        if (States.Count > 4 || Severities.Count > 7 || Classifications.Count > 3 || States.Any(x => !Enum.IsDefined(x))
            || Severities.Any(x => !Enum.IsDefined(x)) || Classifications.Any(x => !Enum.IsDefined(x))
            || (Ecosystem is { } ecosystem && !Enum.IsDefined(ecosystem)))
            throw new OperationFailure(FailureCode.InvalidArgument, "Unknown finding filter value.");
        if (Package is not null && (Ecosystem is null || Package.Length is 0 or > 1024))
            throw new OperationFailure(FailureCode.InvalidArgument, "A package filter needs an ecosystem and a name of 1–1,024 characters.");
        if (Version is not null && (Package is null || Version.Length is 0 or > 1024))
            throw new OperationFailure(FailureCode.InvalidArgument, "A version filter needs a package and a version of 1–1,024 characters.");
        if (Upgrade is not null && (Version is null || Upgrade.Length is 0 or > 1024))
            throw new OperationFailure(FailureCode.InvalidArgument, "An upgrade filter needs a version and a candidate of 1–1,024 characters.");
        if (Advisory is { Length: 0 or > 128 })
            throw new OperationFailure(FailureCode.InvalidArgument, "An advisory filter has 1–128 characters.");
        if (Query is not null && (Query.Length > 256 || Query.Trim().Length < 3))
            throw new OperationFailure(FailureCode.InvalidArgument, "A text filter has 3–256 characters, not counting surrounding spaces.");
    }
}

/// <summary>
/// Findings of repositories where the caller has SecurityRead, filtered and sorted, with keyset paging. Hidden repositories
/// are excluded before filtering, counting and paging.
/// </summary>
[Operation("security.findings.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api, PlatformRole.Mcp, PlatformRole.AiExecutor, PlatformRole.AiScripts)]
[RequiresRepositories(RepositoryPermissions.SecurityRead)]
[MessagePackObject]
public sealed record ListSecurityFindingsRequest : IOperation<ListSecurityFindingsResponse>
{
    [Key(0)] public SecurityFindingFilter Filter { get; init; } = new();
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(1)] public long? RepositoryId { get; init; }
    [Key(2)] public SecurityFindingSort Sort { get; init; }
    [Key(3)] public string? Cursor { get; init; }
    [Key(4)] public int Limit { get; init; } = 50;
    public void Validate()
    {
        Filter.Validate();
        if (RepositoryId is <= 0 || !Enum.IsDefined(Sort) || Limit is < 1 or > 100 || Cursor is { Length: 0 or > 2048 })
            throw new OperationFailure(FailureCode.InvalidArgument, "Use a positive repository, a known sort, a page limit of 1–100 and a cursor from a previous page.");
    }
}

/// <summary>The cap of list totals: a count stops after one more row than the cap, so its cost stays bounded on large tenants.</summary>
public static class SecurityTotals
{
    public const int Cap = 10_000;
}

[MessagePackObject]
public sealed record ListSecurityFindingsResponse
{
    [Key(0)] public required IReadOnlyList<SecurityFindingRow> Findings { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
    // Matching rows before paging, counted up to SecurityTotals.Cap; TotalCapped when more match.
    [Key(2)] public required long Total { get; init; }
    [Key(3)] public required bool TotalCapped { get; init; }
    // The listed repositories by security state, in state order: findings are current only for the evaluated ones. Empty on a
    // continued page.
    [Key(4)] public IReadOnlyList<RepositorySecurityStateCount> Coverage { get; init; } = [];
}

[MessagePackObject]
public sealed record SecurityFindingRow
{
    [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long FindingId { get; init; }
    [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
    [Key(1)] public required long RepositoryId { get; init; }
    [Key(2)] public required string RepositoryName { get; init; }
    [Key(3)] public required SecurityAdvisoryHeading Advisory { get; init; }
    [Key(4)] public required DependencyEcosystem Ecosystem { get; init; }
    [Key(5)] public required string PackageName { get; init; }
    [Key(6)] public required SecurityFindingOrigin Origin { get; init; }
    // The installed or declared version, the declared constraint or the GitHub Actions ref.
    [Key(7)] public required string Subject { get; init; }
    [Key(8)] public required string ManifestPath { get; init; }
    // True when any instance is direct; null when no instance states it.
    [Key(9)] public bool? IsDirect { get; init; }
    // The finding's own severity: the group's, or the highest affected-level severity of its matched entries.
    [Key(10)] public required SecuritySeverity Severity { get; init; }
    [Key(11)] public required IReadOnlyList<string> FixedVersions { get; init; }
    [Key(12)] public required SecurityFindingState State { get; init; }
    [Key(13)] public required DateTimeOffset FirstDetectedAt { get; init; }
    [Key(14)] public required long Revision { get; init; }
}

/// <summary>
/// One finding with its match, the matched entries' ranges, the instances and evidenced path in the serving build, its
/// dismissal and the other findings of the same advisory in the repository. No source snippet is returned; the manifest
/// can be opened in the code browser only by callers with CodeRead.
/// </summary>
[Operation("security.findings.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api, PlatformRole.Mcp, PlatformRole.AiExecutor, PlatformRole.AiScripts)]
[RequiresRepository(RepositoryPermissions.SecurityRead)]
[MessagePackObject]
public sealed record GetSecurityFindingRequest : IOperation<GetSecurityFindingResponse>
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [RepositoryTarget]
    [Key(0)] public required long RepositoryId { get; init; }
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [Key(1)] public required long FindingId { get; init; }
    public void Validate()
    {
        if (RepositoryId <= 0 || FindingId <= 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "Positive repository and finding IDs are required.");
    }
}

[MessagePackObject]
public sealed record GetSecurityFindingResponse
{
    [Key(0)] public required SecurityFindingRow Finding { get; init; }
    [Key(1)] public required SecurityMatchKind MatchKind { get; init; }
    [Key(2)] public SecurityUncertainReason? UncertainReason { get; init; }
    [Key(3)] public SecurityResolution? Resolution { get; init; }
    [Key(4)] public Guid? ResolvedBuildId { get; init; }
    [Key(5)] public required Guid FirstDetectedBuildId { get; init; }
    // The finding's last sighting: for an unresolved finding the later of its own and the repository's last full
    // evaluation, for a resolved one the last sighting before it resolved; and whether that build is still serving.
    [Key(6)] public required Guid LastSeenBuildId { get; init; }
    [Key(7)] public required bool LastSeenBuildServing { get; init; }
    [Key(8)] public required DateTimeOffset LastSeenAt { get; init; }
    [Key(9)] public required IReadOnlyList<SecurityMatchedEntry> Matches { get; init; }
    // Instances in the serving build; empty when the last-seen build no longer serves.
    [Key(10)] public required IReadOnlyList<SecurityFindingInstance> Instances { get; init; }
    // Null when no evidenced path exists ("Dependency path not available").
    [Key(11)] public SecurityEvidencedPath? Path { get; init; }
    [Key(12)] public SecurityDismissal? Dismissal { get; init; }
    [Key(13)] public required IReadOnlyList<SecurityFindingRow> RelatedFindings { get; init; }
    // The latest modification of the group's active member records.
    [Key(14)] public DateTimeOffset? AdvisoryModified { get; init; }
    // The caller may open the manifest in the code browser.
    [Key(15)] public required bool CodeReadable { get; init; }
    // The repository's last full evaluation: its build and time; null before the first.
    [Key(16)] public Guid? EvaluatedBuildId { get; init; }
    [Key(17)] public DateTimeOffset? EvaluatedAt { get; init; }
    // The coverage state of the repository's serving build, shown beside the evaluated build (Scanned, Pending, Failed,
    // Disabled).
    [Key(18)] public required RepositorySecurityState CoverageState { get; init; }
    // When the finding resolved; null while unresolved.
    [Key(19)] public DateTimeOffset? ResolvedAt { get; init; }
    // The commit of the last-seen build, at which the evidence files are read; null when the build is not recorded.
    [Key(20)] public string? EvidenceCommit { get; init; }
    // Where the dependency is declared: the declaring requirement of a declared subject, or for an installed one the declarations
    // of its direct dependency in the manifests its lockfile owns (empty when none declares it or the evidence is not current).
    [Key(21)] public required IReadOnlyList<SecurityDeclaration> Declarations { get; init; }
}

/// <summary>
/// A declaration in a manifest: the package name and constraint as written in <see cref="Path"/>, with its specification (the
/// supplied constraint and its source, strength, activation). <see cref="IntroducesTransitive"/> marks the declaration of the
/// direct dependency that introduces a transitive vulnerable package, which is not a declaration of the vulnerable package itself.
/// </summary>
[MessagePackObject]
public sealed record SecurityDeclaration
{
    [Key(0)] public required string Path { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required string Constraint { get; init; }
    [Key(3)] public required bool IntroducesTransitive { get; init; }
    [Key(4)] public required DependencySpecification Specification { get; init; }
}

/// <summary>A member record's affected entry that gave the finding's result, with its ranges as published.</summary>
[MessagePackObject]
public sealed record SecurityMatchedEntry
{
    [Key(0)] public required AdvisoryAttribution Source { get; init; }
    [Key(1)] public required int AffectedOrdinal { get; init; }
    [Key(2)] public required SecurityMatchKind MatchKind { get; init; }
    [Key(3)] public AdvisoryRangeKind? RangeKind { get; init; }
    [Key(4)] public required IReadOnlyList<SecurityAffectedRange> Ranges { get; init; }
    [Key(5)] public required IReadOnlyList<string> FixedVersions { get; init; }
}

[MessagePackObject]
public sealed record SecurityAffectedRange
{
    [Key(0)] public required AdvisoryRangeKind Kind { get; init; }
    [Key(1)] public required IReadOnlyList<SecurityRangeEvent> Events { get; init; }
}

[MessagePackObject]
public sealed record SecurityRangeEvent
{
    [Key(0)] public required AdvisoryRangeEventKind Kind { get; init; }
    [Key(1)] public required string Value { get; init; }
}

[MessagePackObject]
public sealed record SecurityFindingInstance
{
    [Key(0)] public required string Path { get; init; }
    [Key(1)] public string? Location { get; init; }
    [Key(2)] public bool? IsDirect { get; init; }
    [Key(3)] public required string Version { get; init; }
}

/// <summary>
/// The shortest evidenced requirement chain from the manifest root to an instance, as package names and versions, and the
/// number of other chains of the same length.
/// </summary>
[MessagePackObject]
public sealed record SecurityEvidencedPath
{
    [Key(0)] public required IReadOnlyList<SecurityPathStep> Steps { get; init; }
    [Key(1)] public required long OtherPaths { get; init; }
}

[MessagePackObject]
public sealed record SecurityPathStep
{
    [Key(0)] public required string Name { get; init; }
    [Key(1)] public required string Version { get; init; }
}

[MessagePackObject]
public sealed record SecurityDismissal
{
    [Key(0)] public required VulnerabilityDismissalReason Reason { get; init; }
    [Key(1)] public string? Comment { get; init; }
    [Key(2)] public required Guid DismissedBy { get; init; }
    [Key(3)] public required DateTimeOffset DismissedAt { get; init; }
    // The dismissing actor's name in the tenant directory; null when the actor is unnamed or no longer a member.
    [Key(4)] public string? DismissedByName { get; init; }
}

/// <summary>The findings of one repository, filtered and paged like the queue, with the repository's security coverage.</summary>
[Operation("security.repository_findings.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Mcp, PlatformRole.AiExecutor, PlatformRole.AiScripts)]
[RequiresRepository(RepositoryPermissions.SecurityRead)]
[MessagePackObject]
public sealed record ListRepositorySecurityFindingsRequest : IOperation<ListRepositorySecurityFindingsResponse>
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [RepositoryTarget]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public SecurityFindingFilter Filter { get; init; } = new();
    [Key(2)] public SecurityFindingSort Sort { get; init; }
    [Key(3)] public string? Cursor { get; init; }
    [Key(4)] public int Limit { get; init; } = 50;
    public void Validate()
    {
        Filter.Validate();
        if (RepositoryId <= 0 || !Enum.IsDefined(Sort) || Limit is < 1 or > 100 || Cursor is { Length: 0 or > 2048 })
            throw new OperationFailure(FailureCode.InvalidArgument, "Use a positive repository, a known sort, a page limit of 1–100 and a cursor from a previous page.");
    }
}

[MessagePackObject]
public sealed record ListRepositorySecurityFindingsResponse
{
    [Key(0)] public required IReadOnlyList<SecurityFindingRow> Findings { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
    [Key(2)] public required RepositorySecurityCoverage Coverage { get; init; }
    // Matching rows before paging, counted up to SecurityTotals.Cap; TotalCapped when more match.
    [Key(3)] public required long Total { get; init; }
    [Key(4)] public required bool TotalCapped { get; init; }
}

/// <summary>A repository's security coverage: its state, the evaluated build and the coverage details of that build.</summary>
[Operation("security.coverage.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepository(RepositoryPermissions.SecurityRead)]
[MessagePackObject]
public sealed record GetRepositorySecurityCoverageRequest : IOperation<GetRepositorySecurityCoverageResponse>
{
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString | JsonNumberHandling.WriteAsString)]
    [RepositoryTarget]
    [Key(0)] public required long RepositoryId { get; init; }
    public void Validate()
    {
        if (RepositoryId <= 0)
            throw new OperationFailure(FailureCode.InvalidArgument, "A positive repository ID is required.");
    }
}

[MessagePackObject]
public sealed record GetRepositorySecurityCoverageResponse
{
    [Key(0)] public required RepositorySecurityCoverage Coverage { get; init; }
}

[MessagePackObject]
public sealed record RepositorySecurityCoverage
{
    [Key(0)] public required RepositorySecurityState State { get; init; }
    [Key(1)] public Guid? ServingBuildId { get; init; }
    // The build of the last full evaluation; findings are "evidence as of" this build.
    [Key(2)] public Guid? EvaluatedBuildId { get; init; }
    [Key(3)] public DateTimeOffset? EvaluatedAt { get; init; }
    // Scanned or ActionsOnly with a coverage detail other than evaluated subjects: "scanned, partial".
    [Key(4)] public required bool Partial { get; init; }
    // Findings that are neither resolved nor dismissed, by detection: Open (affected) and Uncertain. Scanned with neither means no known
    // vulnerabilities in the evaluated part.
    [Key(5)] public required long OpenFindings { get; init; }
    [Key(6)] public required long UncertainFindings { get; init; }
    [Key(7)] public required IReadOnlyList<SecurityCoverageCount> Details { get; init; }
    [Key(8)] public required AdvisoryFreshness Freshness { get; init; }
}

[MessagePackObject]
public sealed record SecurityCoverageCount
{
    [Key(0)] public required DependencyEcosystem Ecosystem { get; init; }
    [Key(1)] public required SecurityCoverageKind Kind { get; init; }
    [Key(2)] public required long Count { get; init; }
}

public static class SecurityCoverageCategories
{
    /// <summary>The category of a coverage kind; null for <see cref="SecurityCoverageKind.EvaluatedSubjects"/>.</summary>
    public static SecurityCoverageCategory? Of(SecurityCoverageKind kind) => kind switch
    {
        SecurityCoverageKind.EvaluatedSubjects => null,
        SecurityCoverageKind.FilesNotParsed => SecurityCoverageCategory.NotRead,
        SecurityCoverageKind.UnsupportedPackages or SecurityCoverageKind.UnsupportedDeclared or SecurityCoverageKind.UnsupportedFiles
            or SecurityCoverageKind.OtherRegistry or SecurityCoverageKind.GitOnlyAdvisory
            or SecurityCoverageKind.SuffixedAdvisories => SecurityCoverageCategory.Unsupported,
        SecurityCoverageKind.CommitOrDigestPin or SecurityCoverageKind.GitOrUrlSource
            or SecurityCoverageKind.NoVersion or SecurityCoverageKind.SymbolicReference or SecurityCoverageKind.InvalidVersion
            => SecurityCoverageCategory.NotIdentifiable,
        SecurityCoverageKind.ManifestsWithoutLockfile or SecurityCoverageKind.OwnershipNotEstablished or SecurityCoverageKind.ActionTagNameOnly
            or SecurityCoverageKind.UnresolvedVersionProperty or SecurityCoverageKind.CatalogAlias or SecurityCoverageKind.ManagedOutsideCheckout
            or SecurityCoverageKind.NotRecordedByLockfile or SecurityCoverageKind.PartlyAffectedRanges => SecurityCoverageCategory.NotResolved,
        SecurityCoverageKind.DeclaredRangesNotEvaluated or SecurityCoverageKind.DeclaredRangeManifests or SecurityCoverageKind.UnclassifiedConstraint
            => SecurityCoverageCategory.GrammarNotEvaluated,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}

/// <summary>
/// The advisory directory: the group of an exact member token (ignoring case) alone, otherwise groups found by a member
/// token prefix or by title, with their affected repository count among repositories where the caller has SecurityRead.
/// Under a package filter, the count and AffectedOnly cover only that package's findings. Advisory content is public reference data.
/// </summary>
[Operation("security.advisories.list", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api, PlatformRole.Mcp, PlatformRole.AiExecutor, PlatformRole.AiScripts)]
[RequiresRepositories(RepositoryPermissions.SecurityRead)]
[MessagePackObject]
public sealed record ListSecurityAdvisoriesRequest : IOperation<ListSecurityAdvisoriesResponse>
{
    [Key(0)] public string? Query { get; init; }
    [Key(1)] public IReadOnlyList<SecuritySeverity> Severities { get; init; } = [];
    // Only groups with an unresolved finding in a visible repository; under a package filter, a finding of that package.
    [Key(2)] public bool AffectedOnly { get; init; }
    [Key(3)] public string? Cursor { get; init; }
    [Key(4)] public int Limit { get; init; } = 50;
    // Only groups with an affected entry for the package, whether or not it affects the workspace. Package is canonicalized by
    // the ecosystem's advisory naming rule and requires Ecosystem.
    [Key(5)] public DependencyEcosystem? Ecosystem { get; init; }
    [Key(6)] public string? Package { get; init; }
    public void Validate()
    {
        if (Query is { Length: 0 or > 256 } || Severities.Count > 7 || Severities.Any(x => !Enum.IsDefined(x)) || Cursor is { Length: 0 or > 4096 } || Limit is < 1 or > 100)
            throw new OperationFailure(FailureCode.InvalidArgument, "Use a query of 1–256 characters, known severities, an optional valid cursor and a page limit of 1–100.");
        if ((Ecosystem is { } ecosystem && !Enum.IsDefined(ecosystem)) || Package is not null != Ecosystem is not null || Package is { Length: 0 or > 1024 })
            throw new OperationFailure(FailureCode.InvalidArgument, "A package filter needs a known ecosystem and a name of 1–1,024 characters.");
    }
}

[MessagePackObject]
public sealed record ListSecurityAdvisoriesResponse
{
    [Key(0)] public required IReadOnlyList<SecurityAdvisoryRow> Advisories { get; init; }
    [Key(1)] public string? NextCursor { get; init; }
    // Matching rows before paging, counted up to SecurityTotals.Cap; TotalCapped when more match.
    [Key(2)] public required long Total { get; init; }
    [Key(3)] public required bool TotalCapped { get; init; }
}

[MessagePackObject]
public sealed record SecurityAdvisoryRow
{
    [Key(0)] public required SecurityAdvisoryHeading Advisory { get; init; }
    // Member record IDs and aliases other than the display ID.
    [Key(1)] public required IReadOnlyList<string> Aliases { get; init; }
    [Key(2)] public DateTimeOffset? Published { get; init; }
    [Key(3)] public DateTimeOffset? Modified { get; init; }
    // Visible repositories with an unresolved finding of the group; under a package filter, a finding of that package.
    [Key(4)] public required long AffectedRepositories { get; init; }
    // Under a package filter, the affected entries of active members for that package; otherwise empty.
    [Key(5)] public required IReadOnlyList<SecurityAffectedPackage> PackageEntries { get; init; }
}

// Yes: an open finding in a repository whose evaluation is current. No: none, and every repository the purpose admits is
// current. Unknown: none, and some of those repositories are not current.
public enum SecurityAdvisoryMarker { Yes, No, Unknown }

/// <summary>
/// Advisory ID completion. With a prefix, over every active advisory group, which is public reference data: a member token
/// equal to the prefix (ignoring case) first, then member tokens under the prefix in index order, one suggestion per group.
/// Titles are shown, never matched. Without a prefix, the active groups with open findings in current repositories the
/// marker counts (a merged group's findings count for the group it was merged into), by affected repositories descending,
/// then display ID. The marker counts repositories where the caller has SecurityRead, and CodeRead for the SearchScope
/// purpose; it is absent without such a repository.
/// </summary>
[Operation("security.advisories.complete", PlatformRole.Gateway)]
[Expose(PlatformRole.Web)]
[RequiresRepositories(RepositoryPermissions.SecurityRead)]
[MessagePackObject]
public sealed record CompleteSecurityAdvisoriesRequest : IOperation<CompleteSecurityAdvisoriesResponse>
{
    [Key(0)] public CompletionPurpose Purpose { get; init; }
    [Key(1)] public string? Prefix { get; init; }
    [Key(2)] public int Limit { get; init; } = 10;
    public void Validate()
    {
        if (!Enum.IsDefined(Purpose) || (Prefix is not null && System.Text.Encoding.UTF8.GetByteCount(Prefix) is < 1 or > 120) || Limit is < 1 or > 20)
            throw new OperationFailure(FailureCode.InvalidArgument, "Use a known purpose, no prefix or a prefix of 1–120 bytes, and a limit of 1–20.");
    }
}

[MessagePackObject]
public sealed record CompleteSecurityAdvisoriesResponse
{
    [Key(0)] public required IReadOnlyList<SecurityAdvisorySuggestion> Suggestions { get; init; }
    [Key(1)] public required bool HasMore { get; init; }
    // The repositories the marker counts whose evaluation is not current, per security state.
    [Key(2)] public required IReadOnlyList<RepositorySecurityStateCount> NotCurrent { get; init; }
}

[MessagePackObject]
public sealed record SecurityAdvisorySuggestion
{
    [Key(0)] public required string DisplayId { get; init; }
    // The member token that matched when it differs from the display ID (an alias).
    [Key(1)] public string? MatchedToken { get; init; }
    [Key(2)] public string? Title { get; init; }
    [Key(3)] public SecurityAdvisoryMarker? Marker { get; init; }
}

/// <summary>
/// One advisory group: members, aliases, severity, CWEs, dates, affected packages and ranges of active members,
/// references and description, each with its member's attribution, and the unresolved findings in visible repositories.
/// </summary>
[Operation("security.advisories.get", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api, PlatformRole.Mcp, PlatformRole.AiExecutor, PlatformRole.AiScripts)]
[RequiresRepositories(RepositoryPermissions.SecurityRead)]
[MessagePackObject]
public sealed record GetSecurityAdvisoryRequest : IOperation<GetSecurityAdvisoryResponse>
{
    // Any member record ID or alias.
    [Key(0)] public required string Advisory { get; init; }
    public void Validate()
    {
        if (Advisory.Length is 0 or > 128)
            throw new OperationFailure(FailureCode.InvalidArgument, "An advisory ID has 1–128 characters.");
    }
}

[MessagePackObject]
public sealed record GetSecurityAdvisoryResponse
{
    [Key(0)] public required SecurityAdvisoryHeading Advisory { get; init; }
    [Key(1)] public required IReadOnlyList<string> Aliases { get; init; }
    [Key(2)] public required IReadOnlyList<SecurityAdvisoryMember> Members { get; init; }
    // The CVSS v3 score and vector of the severity member, and the publisher severity when it differs from the CVSS rating.
    [Key(3)] public decimal? CvssV3Score { get; init; }
    [Key(4)] public string? CvssV3Vector { get; init; }
    [Key(5)] public SecuritySeverity? PublisherSeverity { get; init; }
    [Key(6)] public required IReadOnlyList<SecurityAffectedPackage> AffectedPackages { get; init; }
    // Unresolved findings of the group in visible repositories, grouped by repository; at most 1,000 findings.
    [Key(7)] public required IReadOnlyList<SecurityRepositoryFindings> AffectedInWorkspace { get; init; }
    [Key(8)] public required bool AffectedTruncated { get; init; }
    // Every CWE its members name, in ID order, with the name and summary of the imported CWE list.
    [Key(9)] public required IReadOnlyList<SecurityWeakness> Weaknesses { get; init; }
    // The imported CWE list release, for attribution; null before the first import.
    [Key(10)] public WeaknessCatalogueRelease? WeaknessCatalogue { get; init; }
    // The visible repositories by security state, in state order: AffectedInWorkspace covers the evaluated ones.
    [Key(11)] public IReadOnlyList<RepositorySecurityStateCount> Coverage { get; init; } = [];
}

/// <summary>A CWE named by an advisory. Name and summary are null when the imported CWE list has no such entry.</summary>
[MessagePackObject]
public sealed record SecurityWeakness
{
    [Key(0)] public required string CweId { get; init; }
    [Key(1)] public string? Name { get; init; }
    [Key(2)] public string? Summary { get; init; }
}

/// <summary>A release of MITRE's CWE list, whose content is © The MITRE Corporation and used under the CWE terms of use.</summary>
[MessagePackObject]
public sealed record WeaknessCatalogueRelease
{
    [Key(0)] public required string Version { get; init; }
    [Key(1)] public required DateTimeOffset Released { get; init; }
}

[MessagePackObject]
public sealed record SecurityAdvisoryMember
{
    [Key(0)] public required AdvisoryAttribution Source { get; init; }
    [Key(1)] public string? Summary { get; init; }
    [Key(2)] public string? Details { get; init; }
    [Key(3)] public DateTimeOffset? Published { get; init; }
    [Key(4)] public required DateTimeOffset Modified { get; init; }
    [Key(5)] public DateTimeOffset? Withdrawn { get; init; }
    // Withdrawn and unlisted members are shown but do not match.
    [Key(6)] public required bool Active { get; init; }
    [Key(7)] public required SecuritySeverity Severity { get; init; }
    [Key(8)] public required IReadOnlyList<string> Cwes { get; init; }
    [Key(9)] public required IReadOnlyList<SecurityAdvisoryReference> References { get; init; }
    // Record-level severity entries as published (CVSS vectors and others); a NotCalculated severity has only v4 or v2 vectors.
    [Key(10)] public required IReadOnlyList<SecuritySeverityVector> Vectors { get; init; }
}

[MessagePackObject]
public sealed record SecuritySeverityVector
{
    // CVSS_V2, CVSS_V3, CVSS_V4, Ubuntu or the published type text.
    [Key(0)] public required string Type { get; init; }
    [Key(1)] public required string Score { get; init; }
}

[MessagePackObject]
public sealed record SecurityAdvisoryReference
{
    [Key(0)] public required string Type { get; init; }
    [Key(1)] public required string Url { get; init; }
}

[MessagePackObject]
public sealed record SecurityAffectedPackage
{
    [Key(0)] public required AdvisoryAttribution Source { get; init; }
    [Key(1)] public required int AffectedOrdinal { get; init; }
    // The OSV ecosystem and package name as published; Ecosystem is null when the platform has no mapping for it.
    [Key(2)] public string? OsvEcosystem { get; init; }
    [Key(3)] public DependencyEcosystem? Ecosystem { get; init; }
    [Key(4)] public string? Name { get; init; }
    [Key(5)] public required IReadOnlyList<SecurityAffectedRange> Ranges { get; init; }
    [Key(6)] public required IReadOnlyList<string> Versions { get; init; }
    [Key(7)] public required IReadOnlyList<string> FixedVersions { get; init; }
}

[MessagePackObject]
public sealed record SecurityRepositoryFindings
{
    [JsonNumberHandling(JsonNumberHandling.WriteAsString)]
    [Key(0)] public required long RepositoryId { get; init; }
    [Key(1)] public required string Name { get; init; }
    [Key(2)] public required IReadOnlyList<SecurityFindingRow> Findings { get; init; }
}

/// <summary>
/// Findings of one package per version and state in repositories where the caller has SecurityRead, with the advisories
/// of each version's unresolved findings and its upgrade candidate, and the package's advisories over all versions.
/// </summary>
[Operation("security.packages.findings", PlatformRole.Gateway)]
[Expose(PlatformRole.Web, PlatformRole.Api)]
[RequiresRepositories(RepositoryPermissions.SecurityRead)]
[MessagePackObject]
public sealed record GetPackageFindingsRequest : IOperation<GetPackageFindingsResponse>
{
    [Key(0)] public required DependencyEcosystem Ecosystem { get; init; }
    // The canonical name.
    [Key(1)] public required string Name { get; init; }
    public void Validate()
    {
        if (!Enum.IsDefined(Ecosystem) || Name.Length is 0 or > 1024)
            throw new OperationFailure(FailureCode.InvalidArgument, "A known ecosystem and a package name of 1–1,024 characters are required.");
    }
}

[MessagePackObject]
public sealed record GetPackageFindingsResponse
{
    [Key(0)] public required IReadOnlyList<SecurityPackageVersionFindings> Versions { get; init; }
    // Advisories with unresolved findings of any version, by severity, then repositories, then advisory ID.
    [Key(1)] public required IReadOnlyList<SecurityPackageAffectingAdvisory> Advisories { get; init; }
}

[MessagePackObject]
public sealed record SecurityPackageVersionFindings
{
    [Key(0)] public required SecurityFindingOrigin Origin { get; init; }
    [Key(1)] public required string Subject { get; init; }
    [Key(2)] public required long Open { get; init; }
    [Key(3)] public required long Uncertain { get; init; }
    [Key(4)] public required long Dismissed { get; init; }
    [Key(5)] public required long Resolved { get; init; }
    [Key(6)] public required long Repositories { get; init; }
    // Advisories with unresolved findings of the version, in severity order.
    [Key(7)] public required IReadOnlyList<SecurityPackageAdvisory> Advisories { get; init; }
    // The published fixed version that addresses the most open findings of the version, chosen as for the overview's upgrade
    // candidates; null without one or while it is pending.
    [Key(8)] public SecurityPackageUpgrade? Upgrade { get; init; }
    // The version has open findings with a concrete version whose upgrade candidates are not evaluated yet.
    [Key(9)] public required bool UpgradePending { get; init; }
}

/// <summary>An upgrade candidate of one package version (<see cref="SecurityUpgradeCandidate"/>).</summary>
[MessagePackObject]
public sealed record SecurityPackageUpgrade
{
    [Key(0)] public required string Candidate { get; init; }
    [Key(1)] public required long AddressedFindings { get; init; }
    [Key(2)] public required long OpenFindings { get; init; }
    // Advisories that still affect the candidate, or may.
    [Key(3)] public required long RemainingAdvisories { get; init; }
}

/// <summary>An advisory with unresolved findings of a package: the versions they are of and the repositories they are in.</summary>
[MessagePackObject]
public sealed record SecurityPackageAffectingAdvisory
{
    [Key(0)] public required SecurityAdvisoryHeading Advisory { get; init; }
    // The finding origins and subjects, installed first, then by subject.
    [Key(1)] public required IReadOnlyList<SecurityPackageVersionKey> Versions { get; init; }
    // Distinct repositories with an unresolved finding of the advisory for this package.
    [Key(2)] public required long Repositories { get; init; }
    [Key(3)] public required long Open { get; init; }
    [Key(4)] public required long Uncertain { get; init; }
    [Key(5)] public required long Dismissed { get; init; }
}

[MessagePackObject]
public sealed record SecurityPackageVersionKey
{
    [Key(0)] public required SecurityFindingOrigin Origin { get; init; }
    [Key(1)] public required string Subject { get; init; }
}

[MessagePackObject]
public sealed record SecurityPackageAdvisory
{
    [Key(0)] public required SecurityAdvisoryHeading Advisory { get; init; }
    // Fixed versions stated by the findings' matched entries.
    [Key(1)] public required IReadOnlyList<string> FixedVersions { get; init; }
    [Key(2)] public required long Open { get; init; }
    [Key(3)] public required long Uncertain { get; init; }
    [Key(4)] public required long Dismissed { get; init; }
}
