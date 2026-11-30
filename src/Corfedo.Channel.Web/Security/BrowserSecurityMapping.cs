using Corfedo.Contracts.Vulnerabilities;
using Corfedo.Contracts.Dependencies;

namespace Corfedo.Channel.Web;

internal static class BrowserSecurityMapping
{
    private static T As<T>(Enum value) where T : struct, Enum => BrowserSearchMapping.As<T>(value);
    private static string Id(long id) => BrowserMapping.Revision(id);

    internal static BrowserSecurityOverview Overview(GetSecurityOverviewResponse overview) => new()
    {
        OpenFindings = overview.OpenFindings, UncertainFindings = overview.UncertainFindings, AffectedRepositories = overview.AffectedRepositories,
        CriticalFindings = overview.CriticalFindings, Coverage = States(overview.Coverage), CleanRepositories = overview.CleanRepositories,
        Freshness = Freshness(overview.Freshness),
        NeedsAttention = overview.NeedsAttention.Select(x => new BrowserSecurityAttentionGroup { Advisory = Heading(x.Advisory),
            Ecosystem = As<BrowserDependencyEcosystem>(x.Ecosystem), PackageName = x.PackageName, Subject = x.Subject,
            Severity = As<BrowserSecuritySeverity>(x.Severity), FixedVersions = x.FixedVersions, Repositories = x.Repositories, Findings = x.Findings }).ToArray(),
        MostAffectedRepositories = overview.MostAffectedRepositories.Select(x => new BrowserSecurityRepositoryCount { RepositoryId = Id(x.RepositoryId),
            Name = x.Name, OpenFindings = x.OpenFindings, Severities = Severities(x.Severities) }).ToArray(),
        RecentAdvisories = overview.RecentAdvisories.Select(x => new BrowserSecurityRecentAdvisory { Advisory = Heading(x.Advisory), Published = x.Published,
            OpenFindings = x.OpenFindings }).ToArray(),
        Severities = Severities(overview.Severities),
        Directness = new() { Direct = overview.Directness.Direct, Transitive = overview.Directness.Transitive, Unknown = overview.Directness.Unknown },
        MalwarePackages = overview.MalwarePackages,
        UpgradeCandidates = overview.UpgradeCandidates.Select(x => new BrowserSecurityUpgradeCandidate { Ecosystem = As<BrowserDependencyEcosystem>(x.Ecosystem),
            CanonicalName = x.CanonicalName, PackageName = x.PackageName, Version = x.Version, Declared = x.Declared, Candidate = x.Candidate, Severity = As<BrowserSecuritySeverity>(x.Severity),
            AddressedFindings = x.AddressedFindings, OpenFindings = x.OpenFindings, RemainingAdvisories = x.RemainingAdvisories }).ToArray(),
        UpgradeCandidatesPending = overview.UpgradeCandidatesPending, Preparing = overview.Preparing
    };

    private static BrowserSecuritySeverityCount[] Severities(IReadOnlyList<SecuritySeverityCount> counts) =>
        [.. counts.Select(x => new BrowserSecuritySeverityCount { Severity = As<BrowserSecuritySeverity>(x.Severity), Findings = x.Findings })];

    internal static BrowserSecurityOverviewCoverage OverviewCoverage(GetSecurityOverviewCoverageResponse coverage) => new()
    {
        Coverage = States(coverage.Coverage), Freshness = Freshness(coverage.Freshness)
    };

    internal static BrowserSecurityTrend Trend(GetSecurityTrendResponse trend) => new()
    {
        Weeks = trend.Weeks.Select(x => new BrowserSecurityTrendWeek { Start = x.Start, Complete = x.Complete, Open = x.Open, New = x.New, FirstScan = x.FirstScan,
            Resolved = x.Resolved, AdvisoryResolved = x.AdvisoryResolved, Dismissed = x.Dismissed, Reopened = x.Reopened, Redetected = x.Redetected,
            Other = x.Other }).ToArray(),
        HasHistory = trend.HasHistory
    };

    internal static IReadOnlyList<BrowserSecurityStateCount> States(IReadOnlyList<RepositorySecurityStateCount> counts) =>
        counts.Select(x => new BrowserSecurityStateCount { State = As<BrowserSecurityState>(x.State), Repositories = x.Repositories }).ToArray();

    private static BrowserAdvisoryFreshness Freshness(AdvisoryFreshness freshness) => new()
    {
        OldestCompletedAt = freshness.OldestCompletedAt,
        Feeds = freshness.Feeds.Select(x => new BrowserAdvisoryFeedFreshness { Feed = x.Feed, Health = As<BrowserAdvisoryFeedHealth>(x.Health),
            LastCompletedAt = x.LastCompletedAt, Warning = x.Warning }).ToArray()
    };

    private static BrowserAdvisoryAttribution? Attribution(AdvisoryAttribution? source) => source is null ? null : new()
    {
        OsvId = source.OsvId, Database = As<BrowserAdvisoryDatabase>(source.Database), Licence = As<BrowserAdvisoryLicence>(source.Licence),
        RecordUrl = source.RecordUrl
    };

    internal static BrowserAdvisoryHeading Heading(SecurityAdvisoryHeading heading) => new()
    {
        GroupId = Id(heading.GroupId), AdvisoryId = heading.AdvisoryId, Title = heading.Title, TitleSource = Attribution(heading.TitleSource),
        Severity = As<BrowserSecuritySeverity>(heading.Severity), SeveritySource = Attribution(heading.SeveritySource),
        Classification = As<BrowserSecurityClassification>(heading.Classification)
    };

    internal static BrowserSecurityFinding Finding(SecurityFindingRow row) => new()
    {
        FindingId = Id(row.FindingId), RepositoryId = Id(row.RepositoryId), RepositoryName = row.RepositoryName, Advisory = Heading(row.Advisory),
        Ecosystem = As<BrowserDependencyEcosystem>(row.Ecosystem), PackageName = row.PackageName, Origin = As<BrowserFindingOrigin>(row.Origin),
        Subject = row.Subject, ManifestPath = row.ManifestPath, IsDirect = row.IsDirect, Severity = As<BrowserSecuritySeverity>(row.Severity),
        FixedVersions = row.FixedVersions, State = As<BrowserFindingState>(row.State), FirstDetectedAt = row.FirstDetectedAt, Revision = Id(row.Revision)
    };

    internal static BrowserRepositorySecurityCoverage Coverage(RepositorySecurityCoverage coverage) => new()
    {
        State = As<BrowserSecurityState>(coverage.State), EvaluatedAt = coverage.EvaluatedAt, Partial = coverage.Partial, OpenFindings = coverage.OpenFindings,
        UncertainFindings = coverage.UncertainFindings,
        Details = coverage.Details.Select(x => new BrowserSecurityCoverageCount { Ecosystem = As<BrowserDependencyEcosystem>(x.Ecosystem),
            Kind = As<BrowserSecurityCoverageKind>(x.Kind), Count = x.Count,
            Category = SecurityCoverageCategories.Of(x.Kind) is { } category ? As<BrowserSecurityCoverageCategory>(category) : null }).ToArray(),
        Freshness = Freshness(coverage.Freshness)
    };

    internal static BrowserSecurityFindingDetail Detail(GetSecurityFindingResponse detail) => new()
    {
        Finding = Finding(detail.Finding), MatchKind = As<BrowserMatchKind>(detail.MatchKind),
        UncertainReason = detail.UncertainReason is { } reason ? As<BrowserUncertainReason>(reason) : null,
        Resolution = detail.Resolution is { } resolution ? As<BrowserFindingResolution>(resolution) : null,
        LastSeenBuildServing = detail.LastSeenBuildServing, LastSeenAt = detail.LastSeenAt,
        Matches = detail.Matches.Select(x => new BrowserSecurityMatchedEntry { Source = Attribution(x.Source)!, AffectedOrdinal = x.AffectedOrdinal,
            MatchKind = As<BrowserMatchKind>(x.MatchKind), RangeKind = x.RangeKind is { } kind ? As<BrowserAdvisoryRangeKind>(kind) : null,
            Ranges = Ranges(x.Ranges), FixedVersions = x.FixedVersions }).ToArray(),
        Instances = detail.Instances.Select(x => new BrowserFindingInstance { Path = x.Path, Location = x.Location, IsDirect = x.IsDirect, Version = x.Version }).ToArray(),
        Path = detail.Path is { } path ? new() { Steps = path.Steps.Select(x => new BrowserEvidencedPathStep { Name = x.Name, Version = x.Version }).ToArray(),
            OtherPaths = path.OtherPaths } : null,
        Dismissal = detail.Dismissal is { } dismissal ? new() { Reason = As<BrowserDismissalReason>(dismissal.Reason), Comment = dismissal.Comment,
            DismissedAt = dismissal.DismissedAt, DismissedByName = dismissal.DismissedByName } : null,
        RelatedFindings = detail.RelatedFindings.Select(Finding).ToArray(), AdvisoryModified = detail.AdvisoryModified, CodeReadable = detail.CodeReadable,
        EvaluatedAt = detail.EvaluatedAt, CoverageState = As<BrowserSecurityState>(detail.CoverageState), ResolvedAt = detail.ResolvedAt,
        EvidenceCommit = detail.EvidenceCommit,
        Declarations = detail.Declarations.Select(x => new BrowserFindingDeclaration
        {
            Path = x.Path, Name = x.Name, Constraint = x.Constraint, IntroducesTransitive = x.IntroducesTransitive, Specification = Specification(x.Specification)
        }).ToArray()
    };

    internal static BrowserDependencySpecification Specification(DependencySpecification specification) => new()
    {
        Strength = specification.Strength is { } strength ? As<BrowserDependencyStrength>(strength) : null,
        Supplied = specification.Supplied is { } supplied
            ? new() { Value = supplied.Value, Path = supplied.Path, Property = supplied.Property }
            : null,
        Condition = specification.Condition
    };

    private static IReadOnlyList<BrowserAffectedRange> Ranges(IReadOnlyList<SecurityAffectedRange> ranges) => ranges.Select(x => new BrowserAffectedRange
    {
        Kind = As<BrowserAdvisoryRangeKind>(x.Kind),
        Events = x.Events.Select(e => new BrowserAdvisoryRangeEvent { Kind = As<BrowserAdvisoryRangeEventKind>(e.Kind), Value = e.Value }).ToArray()
    }).ToArray();

    private static BrowserAffectedPackage AffectedPackage(SecurityAffectedPackage x) => new()
    {
        Source = Attribution(x.Source)!, AffectedOrdinal = x.AffectedOrdinal, OsvEcosystem = x.OsvEcosystem,
        Ecosystem = x.Ecosystem is { } ecosystem ? As<BrowserDependencyEcosystem>(ecosystem) : null, Name = x.Name,
        Ranges = Ranges(x.Ranges), Versions = x.Versions, FixedVersions = x.FixedVersions
    };

    internal static BrowserAdvisoryRow Row(SecurityAdvisoryRow row) => new()
    {
        Advisory = Heading(row.Advisory), Aliases = row.Aliases, Published = row.Published, Modified = row.Modified, AffectedRepositories = row.AffectedRepositories,
        PackageEntries = row.PackageEntries.Select(AffectedPackage).ToArray()
    };

    internal static BrowserAdvisory Advisory(GetSecurityAdvisoryResponse advisory) => new()
    {
        Advisory = Heading(advisory.Advisory), Aliases = advisory.Aliases,
        Members = advisory.Members.Select(x => new BrowserAdvisoryMember { Source = Attribution(x.Source)!, Summary = x.Summary, Details = x.Details,
            Published = x.Published, Modified = x.Modified, Withdrawn = x.Withdrawn, Active = x.Active, Severity = As<BrowserSecuritySeverity>(x.Severity),
            Cwes = x.Cwes, References = x.References.Select(r => new BrowserAdvisoryReference { Type = r.Type, Url = r.Url }).ToArray(),
            Vectors = x.Vectors.Select(v => new BrowserSeverityVector { Type = v.Type, Score = v.Score }).ToArray() }).ToArray(),
        CvssV3Score = advisory.CvssV3Score, CvssV3Vector = advisory.CvssV3Vector,
        PublisherSeverity = advisory.PublisherSeverity is { } severity ? As<BrowserSecuritySeverity>(severity) : null,
        AffectedPackages = advisory.AffectedPackages.Select(AffectedPackage).ToArray(),
        AffectedInWorkspace = advisory.AffectedInWorkspace.Select(x => new BrowserRepositoryFindings { RepositoryId = Id(x.RepositoryId), Name = x.Name,
            Findings = x.Findings.Select(Finding).ToArray() }).ToArray(),
        AffectedTruncated = advisory.AffectedTruncated,
        Weaknesses = advisory.Weaknesses.Select(x => new BrowserWeakness { CweId = x.CweId, Name = x.Name, Summary = x.Summary }).ToArray(),
        WeaknessCatalogue = advisory.WeaknessCatalogue is { } catalogue ? new() { Version = catalogue.Version, Released = catalogue.Released } : null
    };

    internal static BrowserPackageFindings PackageFindings(GetPackageFindingsResponse findings) => new()
    {
        Versions = findings.Versions.Select(x => new BrowserPackageVersionFindings { Origin = As<BrowserFindingOrigin>(x.Origin), Subject = x.Subject,
            Open = x.Open, Uncertain = x.Uncertain, Dismissed = x.Dismissed, Resolved = x.Resolved, Repositories = x.Repositories,
            Advisories = x.Advisories.Select(a => new BrowserPackageAdvisory { Advisory = Heading(a.Advisory), FixedVersions = a.FixedVersions, Open = a.Open,
                Uncertain = a.Uncertain, Dismissed = a.Dismissed }).ToArray(),
            Upgrade = x.Upgrade is { } upgrade ? new() { Candidate = upgrade.Candidate, AddressedFindings = upgrade.AddressedFindings, OpenFindings = upgrade.OpenFindings,
                RemainingAdvisories = upgrade.RemainingAdvisories } : null,
            UpgradePending = x.UpgradePending }).ToArray(),
        Advisories = findings.Advisories.Select(x => new BrowserPackageAffectingAdvisory { Advisory = Heading(x.Advisory),
            Versions = x.Versions.Select(v => new BrowserPackageVersionKey { Origin = As<BrowserFindingOrigin>(v.Origin), Subject = v.Subject }).ToArray(),
            Repositories = x.Repositories, Open = x.Open, Uncertain = x.Uncertain, Dismissed = x.Dismissed }).ToArray()
    };
}
