using Dep = Corfedo.Contracts.Dependencies;
using Vul = Corfedo.Contracts.Vulnerabilities;

namespace Corfedo.Channel.Api;

internal static partial class ApiMapping
{
    public static Vul.ListSecurityFindingsRequest ToApplication(ListSecurityFindings value, long? repositoryId) => new()
    {
        RepositoryId = repositoryId, Sort = Enum<Vul.SecurityFindingSort>(value.Sort), Cursor = value.Cursor, Limit = value.Limit,
        Filter = new()
        {
            States = [.. value.States.Select(x => Enum<Vul.SecurityFindingState>(x))], Severities = [.. value.Severities.Select(x => Enum<Vul.SecuritySeverity>(x))],
            Classifications = [.. value.Classifications.Select(x => Enum<Vul.SecurityClassification>(x))], Ecosystem = Optional<Dep.DependencyEcosystem>(value.Ecosystem),
            Package = value.Package, Advisory = value.Advisory, Query = value.Query, Version = value.Version
        }
    };

    public static SecurityFindingPage ToPublic(Vul.ListSecurityFindingsResponse value) => new()
    {
        Findings = [.. value.Findings.Select(ToPublic)], NextCursor = value.NextCursor, Total = Count(value.Total), TotalCapped = value.TotalCapped
    };

    public static SecurityFinding ToPublic(Vul.SecurityFindingRow value) => new()
    {
        FindingId = ApiNumbers.Format(value.FindingId), Repository = value.RepositoryName, Advisory = ToPublic(value.Advisory),
        Ecosystem = Enum<DependencyEcosystem>(value.Ecosystem), Package = value.PackageName, Origin = Enum<SecurityFindingOrigin>(value.Origin),
        Version = value.Subject, ManifestPath = value.ManifestPath, Direct = value.IsDirect, Severity = Enum<SecuritySeverity>(value.Severity),
        FixedVersions = value.FixedVersions, State = Enum<SecurityFindingState>(value.State), FirstDetectedAt = value.FirstDetectedAt
    };

    public static SecurityAdvisoryHeading ToPublic(Vul.SecurityAdvisoryHeading value) => new()
    {
        AdvisoryId = value.AdvisoryId, Title = value.Title, Severity = Enum<SecuritySeverity>(value.Severity),
        Classification = Enum<SecurityClassification>(value.Classification)
    };

    public static SecurityFindingDetail ToPublic(Vul.GetSecurityFindingResponse value) => new()
    {
        Finding = ToPublic(value.Finding), MatchKind = Enum<SecurityMatchKind>(value.MatchKind), UncertainReason = Optional<SecurityUncertainReason>(value.UncertainReason),
        Resolution = Optional<SecurityResolution>(value.Resolution), ResolvedAt = value.ResolvedAt, LastSeenAt = value.LastSeenAt, EvidenceCommit = value.EvidenceCommit,
        CoverageState = Enum<RepositorySecurityState>(value.CoverageState),
        Matches = [.. value.Matches.Select(x => new SecurityMatchedEntry
        {
            Source = ToPublic(x.Source), MatchKind = Enum<SecurityMatchKind>(x.MatchKind), Ranges = [.. x.Ranges.Select(ToPublic)], FixedVersions = x.FixedVersions
        })],
        Instances = [.. value.Instances.Select(x => new SecurityFindingInstance { Path = x.Path, Location = x.Location, Direct = x.IsDirect, Version = x.Version })],
        Path = value.Path is { } path ? new()
        {
            Steps = [.. path.Steps.Select(x => new SecurityPathStep { Name = x.Name, Version = x.Version })], OtherPaths = Count(path.OtherPaths)
        } : null,
        Declarations = [.. value.Declarations.Select(x => new SecurityDeclaration
        {
            Path = x.Path, Name = x.Name, Constraint = x.Constraint, IntroducesTransitive = x.IntroducesTransitive,
            Specification = Specification(x.Specification)
        })],
        Dismissal = value.Dismissal is { } dismissal ? new()
        {
            Reason = Enum<SecurityDismissalReason>(dismissal.Reason), Comment = dismissal.Comment, DismissedBy = dismissal.DismissedByName,
            DismissedAt = dismissal.DismissedAt
        } : null,
        RelatedFindings = [.. value.RelatedFindings.Select(ToPublic)]
    };

    public static AdvisorySource ToPublic(Vul.AdvisoryAttribution value) => new()
    {
        OsvId = value.OsvId, Database = value.Database.ToString().ToLowerInvariant(), Licence = Licence(value.Licence), RecordUrl = value.RecordUrl
    };

    private static string Licence(Vul.AdvisorySourceLicence licence) => licence switch
    {
        Vul.AdvisorySourceLicence.CcBy40 => "CC-BY-4.0",
        Vul.AdvisorySourceLicence.Cc010 => "CC0-1.0",
        _ => "Apache-2.0"
    };

    public static SecurityAffectedRange ToPublic(Vul.SecurityAffectedRange value) => new()
    {
        Kind = Enum<AdvisoryRangeKind>(value.Kind),
        Events = [.. value.Events.Select(x => new SecurityRangeEvent { Kind = Enum<AdvisoryRangeEventKind>(x.Kind), Value = x.Value })]
    };

    public static Vul.ListSecurityAdvisoriesRequest ToApplication(ListAdvisories value) => new()
    {
        Query = value.Query, Severities = [.. value.Severities.Select(x => Enum<Vul.SecuritySeverity>(x))], AffectedOnly = value.AffectedOnly,
        Ecosystem = Optional<Dep.DependencyEcosystem>(value.Ecosystem), Package = value.Package, Limit = value.Limit,
        Cursor = value.Cursor
    };

    public static AdvisoryPage ToPublic(Vul.ListSecurityAdvisoriesResponse value) => new()
    {
        NextCursor = value.NextCursor, Total = Count(value.Total), TotalCapped = value.TotalCapped,
        Advisories = [.. value.Advisories.Select(x => new AdvisorySummary
        {
            Advisory = ToPublic(x.Advisory), Aliases = x.Aliases, Published = x.Published, Modified = x.Modified,
            AffectedRepositories = Count(x.AffectedRepositories), Packages = [.. x.PackageEntries.Select(ToPublic)]
        })]
    };

    public static AdvisoryPackage ToPublic(Vul.SecurityAffectedPackage value) => new()
    {
        Source = ToPublic(value.Source), OsvEcosystem = value.OsvEcosystem, Ecosystem = Optional<DependencyEcosystem>(value.Ecosystem), Name = value.Name,
        Ranges = [.. value.Ranges.Select(ToPublic)], Versions = value.Versions, FixedVersions = value.FixedVersions
    };

    public static Advisory ToPublic(Vul.GetSecurityAdvisoryResponse value) => new()
    {
        Heading = ToPublic(value.Advisory), Aliases = value.Aliases, CvssV3Score = value.CvssV3Score, CvssV3Vector = value.CvssV3Vector,
        AffectedTruncated = value.AffectedTruncated, AffectedPackages = [.. value.AffectedPackages.Select(ToPublic)],
        Records = [.. value.Members.Select(x => new AdvisoryRecord
        {
            Source = ToPublic(x.Source), Summary = x.Summary, Details = x.Details, Published = x.Published, Modified = x.Modified, Withdrawn = x.Withdrawn,
            Active = x.Active, Severity = Enum<SecuritySeverity>(x.Severity), Cwes = x.Cwes,
            References = [.. x.References.Select(r => new AdvisoryReference { Type = r.Type, Url = r.Url })]
        })],
        AffectedInWorkspace = [.. value.AffectedInWorkspace.Select(x => new AdvisoryRepositoryFindings
        {
            Repository = x.Name, Findings = [.. x.Findings.Select(ToPublic)]
        })],
        Weaknesses = [.. value.Weaknesses.Select(x => new AdvisoryWeakness { CweId = x.CweId, Name = x.Name, Summary = x.Summary })],
        WeaknessCatalogue = value.WeaknessCatalogue is { } release ? new() { Version = release.Version, Released = release.Released } : null
    };
}
