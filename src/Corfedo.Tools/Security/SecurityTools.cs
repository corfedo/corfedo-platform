using System.Globalization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Vulnerabilities;
using Corfedo.Tools.Arguments;
using Corfedo.Tools.Catalog;
using Corfedo.Tools.Dependencies;
using Corfedo.Tools.Records;
using Corfedo.Contracts.Dependencies;
using Corfedo.Tools.Text;

namespace Corfedo.Tools.Security;

/// <summary>
/// list_security_findings, get_security_finding, list_advisories and get_advisory over the security reads. Their items are findings by
/// repository and number and advisories by ID; a finding read also returns its manifest at the evidence revision when the caller may read
/// the repository's code.
/// </summary>
internal static class SecurityTools
{
    private static readonly SecurityFindingState[] Unresolved = [SecurityFindingState.Open, SecurityFindingState.Uncertain];

    public static async Task<ToolResult> ListFindingsAsync(IGateway gateway, ListSecurityFindingsArguments arguments, InvocationAuthority authority,
        CancellationToken cancellationToken)
    {
        var package = arguments.Package is null ? (PackageArgument?)null : PackageArgument.Qualified(arguments.Package, "package");
        var filter = new SecurityFindingFilter
        {
            States = arguments.States is { Length: > 0 } states ? [.. states.Distinct().Select(State)] : Unresolved,
            Severities = [.. (arguments.Severities ?? []).Distinct().SelectMany(Severities)],
            Ecosystem = package?.Ecosystem,
            Package = package?.Name,
            Advisory = arguments.Advisory
        };

        var limit = arguments.Limit ?? RecordLimits.DefaultRecords;
        IReadOnlyList<SecurityFindingRow> findings;
        IReadOnlyList<RepositorySecurityStateCount>? repositoryStates = null;
        string? next, repository = null;
        RepositorySecurityCoverage? coverage = null;
        long total;
        bool capped;
        // One repository's findings with its coverage, or the workspace's findings with the per-repository state counts.
        if (arguments.Repository is { } name)
        {
            var resolved = await RepositoryNames.ResolveAsync(gateway, name, RepositoryPermissions.SecurityRead, authority, cancellationToken);
            var response = await gateway.InvokeAsync(new ListRepositorySecurityFindingsRequest
            {
                RepositoryId = resolved.RepositoryId,
                Filter = filter,
                Cursor = arguments.Continuation,
                Limit = limit
            }, authority, cancellationToken);

            (findings, next, repository, coverage, total, capped) =
                (response.Findings, response.NextCursor, resolved.Name, response.Coverage, response.Total, response.TotalCapped);
        }
        else
        {
            var response = await gateway.InvokeAsync(new ListSecurityFindingsRequest { Filter = filter, Cursor = arguments.Continuation, Limit = limit },
                authority, cancellationToken);
            (findings, next, total, capped, repositoryStates) =
                (response.Findings, response.NextCursor, response.Total, response.TotalCapped, response.Coverage);
        }

        return new ToolOutput
        {
            ResultCount = findings.Count,
            Items = [.. findings.Select(Finding)],
            Render = keys => ToolText.Findings(findings, keys, repository, coverage, next, total, capped, repositoryStates),
            Record = refs => new ListSecurityFindingsResult
            {
                Repository = repository,
                SecurityState = coverage is null ? null : ToolText.Words(coverage.State),
                Repositories = repositoryStates is { Count: > 0 } ? States(repositoryStates) : null,
                Gaps = coverage is null ? null : [.. ToolText.CoverageGaps(coverage.Details).SelectMany(x => x.Gaps.Select(g => new CoverageGapRecord
                {
                    Category = Gap(x.Category),
                    Ecosystem = PackageNames.Token(g.Ecosystem),
                    Gap = ToolText.Words(g.Kind),
                    Count = g.Count
                }))],
                Matching = total,
                MatchingCapped = capped,
                Findings = [.. findings.Select((x, i) => FindingRecord(x, refs[i]))],
                Continuation = next
            }
        };
    }

    public static async Task<ToolResult> GetFindingAsync(IGateway gateway, GetSecurityFindingArguments arguments, InvocationAuthority authority,
        CancellationToken cancellationToken)
    {
        var repository = await RepositoryNames.ResolveAsync(gateway, arguments.Repository, RepositoryPermissions.SecurityRead, authority, cancellationToken);
        var response = await gateway.InvokeAsync(new GetSecurityFindingRequest { RepositoryId = repository.RepositoryId, FindingId = arguments.Finding },
            authority, cancellationToken);
        var finding = response.Finding;
        List<ToolItem> items = [Finding(finding)];
        if (response is { CodeReadable: true, EvidenceCommit: { } commit })
            items.Add(new()
            {
                Kind = ToolItemKind.Source,
                RepositoryId = finding.RepositoryId,
                Repository = finding.RepositoryName,
                Revision = commit,
                Path = finding.ManifestPath
            });

        return new ToolOutput
        {
            ResultCount = 1,
            Items = items,
            Render = keys => ToolText.Finding(response, keys?[0], keys is { Count: > 1 } ? keys[1] : null),
            Record = refs => new GetSecurityFindingResult
            {
                Finding = FindingRecord(finding, refs[0]),
                Revision = Revisions.Short(response.EvidenceCommit),
                FileRef = refs.Count > 1 ? refs[1] : null,
                Match = ToolText.Words(response.MatchKind),
                UncertainReason = response.UncertainReason is { } reason ? ToolText.Words(reason) : null,
                Affected = [.. response.Matches.Select(x => new AffectedRecord
                {
                    Ranges = [.. x.Ranges.Select(ToolText.Range)],
                    Versions = [],
                    Source = x.Source.OsvId
                })],
                Instances = [.. response.Instances.Select(x => new InstanceRecord
                {
                    Path = x.Path,
                    Location = x.Location,
                    Version = x.Version,
                    Directness = Directness(x.IsDirect)
                })],
                DependencyPath = response.Path is { Steps.Count: > 0 } path ? [.. path.Steps.Select(x => $"{x.Name} {x.Version}")] : null,
                OtherPaths = response.Path is { Steps.Count: > 0 } other ? other.OtherPaths : null,
                Declarations = [.. response.Declarations.Select(x => new DeclarationRecord
                {
                    Path = x.Path,
                    Name = x.Name,
                    Constraint = x.Constraint,
                    IntroducesTransitive = x.IntroducesTransitive,
                    Specification = ToolText.SpecificationText(x.Specification)
                })],
                Dismissal = response.Dismissal is { } dismissal
                    ? new()
                    {
                        Reason = ToolText.Words(dismissal.Reason),
                        Dismissed = dismissal.DismissedAt,
                        Comment = dismissal.Comment is { Length: > 0 } c ? c : null
                    }
                    : null,
                Resolution = response.Resolution is { } resolution ? ToolText.Words(resolution) : null,
                Resolved = response.ResolvedAt,
                Detected = finding.FirstDetectedAt,
                LastSeen = response.LastSeenAt,
                Related = [.. response.RelatedFindings.Select(x => new RelatedFinding
                {
                    Finding = x.FindingId,
                    Version = x.Subject,
                    Path = x.ManifestPath,
                    State = x.State
                })]
            }
        };
    }

    public static async Task<ToolResult> ListAdvisoriesAsync(IGateway gateway, ListAdvisoriesArguments arguments, InvocationAuthority authority,
        CancellationToken cancellationToken)
    {
        var package = arguments.Package is null ? (PackageArgument?)null : PackageArgument.Qualified(arguments.Package, "package");
        var response = await gateway.InvokeAsync(new ListSecurityAdvisoriesRequest
        {
            Query = arguments.Query,
            Severities = [.. (arguments.Severities ?? []).Distinct().SelectMany(Severities)],
            AffectedOnly = arguments.Affected ?? false,
            Ecosystem = package?.Ecosystem,
            Package = package?.Name,
            Cursor = arguments.Continuation,
            Limit = arguments.Limit ?? RecordLimits.DefaultRecords
        }, authority, cancellationToken);

        var next = response.NextCursor;
        return new ToolOutput
        {
            ResultCount = response.Advisories.Count,
            Items = [.. response.Advisories.Select(x => Advisory(x.Advisory.AdvisoryId))],
            Render = keys => ToolText.Advisories(response.Advisories, keys, next, response.Total, response.TotalCapped),
            Record = refs => new ListAdvisoriesResult
            {
                Matching = response.Total,
                MatchingCapped = response.TotalCapped,
                Continuation = next,
                Advisories = [.. response.Advisories.Select((x, i) => new AdvisoryRecord
                {
                    Ref = refs[i],
                    Advisory = x.Advisory.AdvisoryId,
                    Severity = ToolText.Severity(x.Advisory.Severity),
                    Classification = x.Advisory.Classification,
                    Title = x.Advisory.Title,
                    Published = x.Published,
                    Affects = x.AffectedRepositories,
                    Packages = [.. x.PackageEntries.Select(ToolText.AffectedName).Distinct(StringComparer.Ordinal)],
                    Aliases = x.Aliases
                })]
            }
        };
    }

    public static async Task<ToolResult> GetAdvisoryAsync(IGateway gateway, GetAdvisoryArguments arguments, InvocationAuthority authority,
        CancellationToken cancellationToken)
    {
        var response = await gateway.InvokeAsync(new GetSecurityAdvisoryRequest { Advisory = arguments.Advisory }, authority, cancellationToken);
        var findings = response.AffectedInWorkspace.SelectMany(x => x.Findings).ToArray();

        return new ToolOutput
        {
            ResultCount = 1,
            Items = [Advisory(response.Advisory.AdvisoryId), .. findings.Select(Finding)],
            Render = keys => ToolText.Advisory(response, keys?[0], keys?.Skip(1).ToArray()),
            Record = refs => AdvisoryRecord(response, refs)
        };
    }

    // The advisory's fields as its text shows them: the active records, or every record of a withdrawn advisory.
    private static GetAdvisoryResult AdvisoryRecord(GetSecurityAdvisoryResponse response, IReadOnlyList<string> refs)
    {
        var heading = response.Advisory;
        var active = response.Members.Where(x => x.Active).ToArray();
        if (active.Length == 0) active = [.. response.Members];
        var index = 1;

        return new()
        {
            Ref = refs[0],
            Advisory = heading.AdvisoryId,
            Severity = ToolText.Severity(heading.Severity),
            Classification = heading.Classification,
            Title = heading.Title,
            Aliases = response.Aliases,
            Scores = [.. (response.CvssV3Score is { } score ? ["CVSS 3 " + score.ToString(CultureInfo.InvariantCulture)] : Array.Empty<string>())
                .Concat(active.SelectMany(x => x.Vectors).Select(x => x.Score).Distinct(StringComparer.Ordinal))],
            Weaknesses = [.. response.Weaknesses.Select(x => x.Name is null ? x.CweId : $"{x.CweId} {x.Name}")],
            Published = active.Select(x => x.Published).Where(x => x is not null).Min(),
            Modified = active.Length > 0 ? active.Max(x => x.Modified) : null,
            Affected = [.. response.AffectedPackages.Select(x => new AffectedRecord
            {
                Package = ToolText.AffectedName(x),
                Ranges = [.. x.Ranges.Select(ToolText.Range)],
                Versions = x.Versions,
                Source = x.Source.OsvId
            })],
            Findings = [.. response.AffectedInWorkspace.SelectMany(repository => repository.Findings.Select(x => new AdvisoryFinding
            {
                Ref = refs[index++],
                Repository = repository.Name,
                Finding = x.FindingId,
                Version = x.Subject,
                Path = x.ManifestPath,
                State = x.State
            }))],
            MoreFindings = response.AffectedTruncated,
            Repositories = States(response.Coverage),
            References = [.. active.SelectMany(x => x.References).Select(x => x.Url).Distinct(StringComparer.Ordinal)],
            Details = [.. active.Select(x => x.Details).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim()).Distinct(StringComparer.Ordinal)]
        };
    }

    private static IReadOnlyList<StateCountRecord> States(IReadOnlyList<RepositorySecurityStateCount> states) =>
        [.. states.Select(x => new StateCountRecord { State = ToolText.Words(x.State), Repositories = x.Repositories })];

    private static FindingRecord FindingRecord(SecurityFindingRow finding, string reference) => new()
    {
        Ref = reference,
        Finding = finding.FindingId,
        Advisory = finding.Advisory.AdvisoryId,
        Severity = ToolText.Severity(finding.Severity),
        State = finding.State,
        Classification = finding.Advisory.Classification,
        Title = finding.Advisory.Title,
        Repository = finding.RepositoryName,
        Package = PackageNames.Token(finding.Ecosystem) + "/" + finding.PackageName,
        Origin = Origin(finding.Origin),
        Version = finding.Subject,
        Directness = Directness(finding.IsDirect),
        Path = finding.ManifestPath,
        Fixed = finding.FixedVersions
    };

    private static ToolItem Finding(SecurityFindingRow finding) => new()
    {
        Kind = ToolItemKind.Finding,
        RepositoryId = finding.RepositoryId,
        Repository = finding.RepositoryName,
        FindingId = finding.FindingId
    };

    private static ToolItem Advisory(string id) => new() { Kind = ToolItemKind.Advisory, Advisory = id };

    private static SecurityFindingState State(FindingStateArgument state) => state switch
    {
        FindingStateArgument.Open => SecurityFindingState.Open,
        FindingStateArgument.Uncertain => SecurityFindingState.Uncertain,
        FindingStateArgument.Dismissed => SecurityFindingState.Dismissed,
        _ => SecurityFindingState.Resolved
    };

    // Unknown covers both severities the browser shows as unknown.
    private static IEnumerable<SecuritySeverity> Severities(SeverityArgument severity) => severity switch
    {
        SeverityArgument.Critical => [SecuritySeverity.Critical],
        SeverityArgument.High => [SecuritySeverity.High],
        SeverityArgument.Medium => [SecuritySeverity.Medium],
        SeverityArgument.Low => [SecuritySeverity.Low],
        SeverityArgument.None => [SecuritySeverity.None],
        _ => [SecuritySeverity.NotCalculated, SecuritySeverity.Unknown]
    };

    private static GapCategory Gap(SecurityCoverageCategory category) => category switch
    {
        SecurityCoverageCategory.NotRead => GapCategory.NotRead,
        SecurityCoverageCategory.Unsupported => GapCategory.NotSupported,
        SecurityCoverageCategory.NotIdentifiable => GapCategory.NoVersionToCheck,
        SecurityCoverageCategory.NotResolved => GapCategory.VersionNotKnown,
        _ => GapCategory.FormNotChecked
    };

    private static PackageOrigin Origin(SecurityFindingOrigin origin) => origin switch
    {
        SecurityFindingOrigin.Declared or SecurityFindingOrigin.DeclaredRange => PackageOrigin.Declared,
        SecurityFindingOrigin.ActionTag => PackageOrigin.Action,
        _ => PackageOrigin.Installed
    };

    private static DependencyDirectness Directness(bool? direct) =>
        direct switch { true => DependencyDirectness.Direct, false => DependencyDirectness.Transitive, null => DependencyDirectness.Unknown };
}
