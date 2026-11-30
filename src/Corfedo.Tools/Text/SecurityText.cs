using System.Globalization;
using System.Text;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Vulnerabilities;

namespace Corfedo.Tools.Text;

// Security records: a finding or advisory is one line in a fixed field order with its title indented on the next line. A record carries its
// citation key first when the caller assigns keys.
public static partial class ToolText
{
    /// <summary>
    /// Findings, one per line:
    /// <c>GHSA-xxxx critical open github.com/acme/api pypi/certifi 2026.10.18 transitive uv.lock fixed 2026.10.19 finding 193</c>, then the
    /// advisory title indented. A repository's findings start with its header, security coverage and what the coverage did not check, one
    /// line per category: <c>version not known: npm 59 manifests without lockfile, 16 ownership not established</c>. Findings across
    /// repositories start with the repositories by security state: <c>security: 20 scanned, 4 failed, 3 pending</c>.
    /// </summary>
    public static string Findings(IReadOnlyList<SecurityFindingRow> findings, IReadOnlyList<string?>? cites, string? repository,
        RepositorySecurityCoverage? coverage, string? continuation, long total, bool capped, IReadOnlyList<RepositorySecurityStateCount>? states = null)
    {
        var text = new StringBuilder();
        if (repository is not null) Header(text, repository, null);
        if (states is { Count: > 0 }) SecurityStates(text, states);
        if (coverage is not null)
        {
            text.Append("security: ").Append(Words(coverage.State)).Append('\n');
            foreach (var (category, gaps) in CoverageGaps(coverage.Details))
                text.Append(GapLabel(category)).Append(": ").Append(string.Join("; ", gaps.GroupBy(x => x.Ecosystem)
                    .Select(g => PackageNames.Token(g.Key) + " " + string.Join(", ", g.Select(x => $"{Number(x.Count)} {Words(x.Kind)}"))))).Append('\n');
        }

        if (findings.Count == 0) text.Append("no findings\n");
        else Matching(text, total, capped, "finding", "findings");
        for (var i = 0; i < findings.Count; i++) Finding(text, findings[i], cites?[i]);
        Continuation(text, continuation);
        return text.ToString();
    }

    /// <summary>The coverage details that limit an answer, by category in the category's order and in the server's order within one.</summary>
    internal static IEnumerable<(SecurityCoverageCategory Category, IReadOnlyList<SecurityCoverageCount> Gaps)> CoverageGaps(
        IReadOnlyList<SecurityCoverageCount> details) =>
        Enum.GetValues<SecurityCoverageCategory>().Select(category => (category, (IReadOnlyList<SecurityCoverageCount>)
            [.. details.Where(x => SecurityCoverageCategories.Of(x.Kind) == category)])).Where(x => x.Item2.Count > 0);

    // "security: 20 scanned, 4 failed, 3 pending": findings come only from the evaluated repositories.
    internal static void SecurityStates(StringBuilder text, IReadOnlyList<RepositorySecurityStateCount> states) =>
        text.Append("security: ").AppendJoin(", ", states.Where(x => x.Repositories > 0).Select(x => $"{Number(x.Repositories)} {Words(x.State)}")).Append('\n');

    internal static string GapLabel(SecurityCoverageCategory category) => category switch
    {
        SecurityCoverageCategory.NotRead => "not read",
        SecurityCoverageCategory.Unsupported => "not supported",
        SecurityCoverageCategory.NotIdentifiable => "no version to check",
        SecurityCoverageCategory.NotResolved => "version not known",
        _ => "form not checked"
    };

    // The number of matching rows before paging: "matching: 1234 findings", or "matching: more than 10000 findings" above the count's cap.
    private static void Matching(StringBuilder text, long total, bool capped, string one, string many) =>
        text.Append("matching: ").Append(capped ? "more than " : "").Append(Count(total, one, many)).Append('\n');

    /// <summary>
    /// One finding: the finding line, then labelled lines for its title, package, match, affected ranges, fixed versions, instances, dependency
    /// path, declarations, dismissal, resolution, dates and the advisory's other findings in the repository.
    /// </summary>
    /// <param name="fileCite">The citation key of the manifest at the evidence revision.</param>
    public static string Finding(GetSecurityFindingResponse response, string? cite, string? fileCite)
    {
        var finding = response.Finding;
        var text = new StringBuilder();
        Header(text, finding.RepositoryName, Revisions.Short(response.EvidenceCommit));
        Cite(text, cite).Append("finding ").Append(Number(finding.FindingId)).Append(' ');
        Safe(text, finding.Advisory.AdvisoryId).Append(' ').Append(Severity(finding.Severity)).Append(' ').Append(Words(finding.State));
        Classification(text, finding.Advisory.Classification).Append('\n');
        if (finding.Advisory.Title is { } title) Safe(text.Append("title: "), title).Append('\n');
        Safe(text.Append("package: "), PackageNames.Token(finding.Ecosystem) + "/" + finding.PackageName);
        Origin(text, finding.Origin);
        Safe(text.Append(' '), finding.Subject).Append(' ').Append(Directness(finding.IsDirect));
        Safe(Cite(text.Append(' '), fileCite), finding.ManifestPath).Append('\n');
        text.Append("match: ").Append(Words(response.MatchKind));
        if (response.UncertainReason is { } reason and not (SecurityUncertainReason.DeclaredVersion or SecurityUncertainReason.ConditionalRange))
            text.Append(", ").Append(Words(reason));
        text.Append('\n');
        if (response.UncertainReason == SecurityUncertainReason.DeclaredVersion)
            Safe(text.Append("uncertain: "), DeclaredVersion(finding.Subject)).Append('\n');
        if (response.UncertainReason == SecurityUncertainReason.ConditionalRange)
            Safe(text.Append("uncertain: "), ConditionalRange(finding.Subject)).Append('\n');
        foreach (var match in response.Matches)
        {
            Safe(text.Append("affected: "), match.Source.OsvId);
            Ranges(text, match.Ranges).Append('\n');
        }

        text.Append("fixed: ").Append(finding.FixedVersions.Count == 0 ? "none" : "");
        Safe(text, string.Join(", ", finding.FixedVersions)).Append('\n');
        foreach (var instance in response.Instances)
        {
            Safe(text.Append("instance: "), instance.Path);
            if (instance.Location is not null) Safe(text.Append(" at "), instance.Location);
            Safe(text.Append(' '), instance.Version).Append(' ').Append(Directness(instance.IsDirect)).Append('\n');
        }

        if (response.Path is { Steps.Count: > 0 } path)
        {
            Safe(text.Append("path: "), string.Join(" > ", path.Steps.Select(x => $"{x.Name} {x.Version}")));
            if (path.OtherPaths > 0)
                text.Append(" (and ").Append(Count(path.OtherPaths, "other path", "other paths")).Append(')');
            text.Append('\n');
        }

        foreach (var declaration in response.Declarations)
        {
            Safe(text.Append(declaration.IntroducesTransitive ? "declared via: " : "declared: "), $"{declaration.Path} {declaration.Name} {declaration.Constraint}".TrimEnd());
            if (SpecificationText(declaration.Specification) is { } specification)
                Safe(text.Append(" ("), specification).Append(')');
            text.Append('\n');
        }

        if (response.Dismissal is { } dismissal)
        {
            text.Append("dismissed: ").Append(Words(dismissal.Reason)).Append(' ').Append(Date(dismissal.DismissedAt));
            if (dismissal.Comment is { Length: > 0 } comment) Safe(text.Append(": "), comment);
            text.Append('\n');
        }

        if (response.Resolution is { } resolution)
            text.Append("resolved: ").Append(Words(resolution)).Append(response.ResolvedAt is { } at ? " " + Date(at) : "").Append('\n');
        text.Append("detected: ").Append(Date(finding.FirstDetectedAt)).Append(", last seen ").Append(Date(response.LastSeenAt)).Append('\n');
        foreach (var related in response.RelatedFindings)
        {
            text.Append("related: finding ").Append(Number(related.FindingId));
            Safe(text.Append(' '), $"{related.Subject} {related.ManifestPath}").Append(' ').Append(Words(related.State)).Append('\n');
        }

        return text.ToString();
    }

    /// <summary>Why a declared version is uncertain: the declaration names an affected version that something outside it can change.</summary>
    internal static string DeclaredVersion(string version) =>
        $"Declared version {version} is affected. Check the version your build uses.";

    internal static string ConditionalRange(string range) =>
        $"Every version {range} allows is affected, but the declaration applies only under a condition.";

    /// <summary>
    /// The facts a declaration's file states beyond its constraint: the supplied constraint and its source file, the condition as
    /// written and the reason its constraint is not classified, or null when it states none of them:
    /// <c>version 8.0.1 from Directory.Packages.props, condition '$(TargetFramework)' == 'net472'</c>.
    /// </summary>
    internal static string? SpecificationText(DependencySpecification specification)
    {
        List<string> parts = [];
        if (specification.Supplied is { } supplied)
            parts.Add($"version {supplied.Value} from {(supplied.Property is { } property ? $"{property} in {supplied.Path}" : supplied.Path)}");
        if (specification.Condition is { } condition) parts.Add($"condition {condition}");
        if (specification.Gap is { } gap)
            parts.Add(gap.Detail is { } detail ? $"{Words(gap.Kind)} {detail}" : Words(gap.Kind));
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    /// <summary>
    /// Advisories, one per line: <c>GHSA-xxxx critical vulnerability published 2026-10-20 affects 1 repository pypi/certifi aliases PYSEC-1</c>,
    /// then the title indented. Packages appear under a package filter.
    /// </summary>
    public static string Advisories(IReadOnlyList<SecurityAdvisoryRow> advisories, IReadOnlyList<string?>? cites, string? continuation, long total,
        bool capped)
    {
        var text = new StringBuilder();
        if (advisories.Count == 0) text.Append("no advisories\n");
        else Matching(text, total, capped, "advisory", "advisories");
        for (var i = 0; i < advisories.Count; i++)
        {
            var row = advisories[i];
            Safe(Cite(text, cites?[i]), row.Advisory.AdvisoryId).Append(' ').Append(Severity(row.Advisory.Severity)).Append(' ')
                .Append(Words(row.Advisory.Classification));
            if (row.Published is { } published) text.Append(" published ").Append(Date(published));
            text.Append(" affects ").Append(Count(row.AffectedRepositories, "repository", "repositories"));
            foreach (var package in row.PackageEntries.Select(AffectedName).Distinct(StringComparer.Ordinal))
                Safe(text.Append(' '), package);
            if (row.Aliases.Count > 0) Safe(text.Append(" aliases "), string.Join(", ", row.Aliases));
            text.Append('\n');
            if (row.Advisory.Title is { } title) Safe(text.Append("  "), title).Append('\n');
        }

        Continuation(text, continuation);
        return text.ToString();
    }

    /// <summary>
    /// One advisory: its line, then labelled lines for title, aliases, severity scores, weaknesses, dates, affected packages with their
    /// ranges, the findings it causes in the caller's repositories and references, then the descriptions of its active records.
    /// </summary>
    /// <param name="findingCites">Per finding in workspace order, its citation key.</param>
    public static string Advisory(GetSecurityAdvisoryResponse response, string? cite, IReadOnlyList<string?>? findingCites)
    {
        var heading = response.Advisory;
        // A withdrawn advisory has no active record; its records are shown as published.
        var active = response.Members.Where(x => x.Active).ToArray();
        if (active.Length == 0) active = [.. response.Members];
        var text = new StringBuilder();
        Safe(Cite(text, cite), heading.AdvisoryId).Append(' ').Append(Severity(heading.Severity)).Append(' ').Append(Words(heading.Classification)).Append('\n');
        if (heading.Title is { } title) Safe(text.Append("title: "), title).Append('\n');
        if (response.Aliases.Count > 0)
            Safe(text.Append("aliases: "), string.Join(", ", response.Aliases)).Append('\n');
        List<string> scores = [];
        if (response.CvssV3Score is { } score)
            scores.Add("CVSS 3 " + score.ToString(CultureInfo.InvariantCulture));
        scores.AddRange(active.SelectMany(x => x.Vectors).Select(x => x.Score).Distinct(StringComparer.Ordinal));
        if (scores.Count > 0) Safe(text.Append("severity: "), string.Join(", ", scores)).Append('\n');
        if (response.Weaknesses.Count > 0)
            Safe(text.Append("weaknesses: "), string.Join(", ", response.Weaknesses.Select(x => x.Name is null ? x.CweId : $"{x.CweId} {x.Name}"))).Append('\n');
        var publishedAt = active.Select(x => x.Published).Where(x => x is not null).Min();
        text.Append("published: ").Append(publishedAt is { } p ? Date(p) : "unknown");
        if (active.Length > 0) text.Append(", modified ").Append(Date(active.Max(x => x.Modified)));
        text.Append('\n');
        foreach (var package in response.AffectedPackages)
        {
            Safe(text.Append("affected: "), AffectedName(package));
            if (package.Ranges.Count > 0) Ranges(text, package.Ranges);
            else if (package.Versions.Count > 0)
                Safe(text.Append(" versions "), string.Join(", ", package.Versions));
            Safe(text.Append(" ("), package.Source.OsvId).Append(")\n");
        }

        var index = 0;
        if (response.Coverage.Count > 0) SecurityStates(text, response.Coverage);
        foreach (var repository in response.AffectedInWorkspace)
            foreach (var finding in repository.Findings)
            {
                Safe(Cite(text.Append("in workspace: "), findingCites?[index++]), repository.Name).Append(" finding ").Append(Number(finding.FindingId));
                Safe(text.Append(' '), $"{finding.Subject} {finding.ManifestPath}").Append(' ').Append(Words(finding.State)).Append('\n');
            }
        if (response.AffectedTruncated)
            text.Append("in workspace: more findings; list them with the advisory filter\n");
        foreach (var url in active.SelectMany(x => x.References).Select(x => x.Url).Distinct(StringComparer.Ordinal))
            Safe(text.Append("reference: "), url).Append('\n');
        foreach (var details in active.Select(x => x.Details).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal))
            SafeLines(text.Append('\n'), details!.Trim()).Append('\n');
        return text.ToString();
    }

    private static void Finding(StringBuilder text, SecurityFindingRow finding, string? cite)
    {
        Safe(Cite(text, cite), finding.Advisory.AdvisoryId).Append(' ').Append(Severity(finding.Severity)).Append(' ').Append(Words(finding.State));
        Classification(text, finding.Advisory.Classification);
        Safe(text.Append(' '), finding.RepositoryName).Append(' ');
        Safe(text, PackageNames.Token(finding.Ecosystem) + "/" + finding.PackageName);
        Origin(text, finding.Origin);
        Safe(text.Append(' '), finding.Subject).Append(' ').Append(Directness(finding.IsDirect));
        Safe(text.Append(' '), finding.ManifestPath);
        if (finding.FixedVersions.Count > 0)
            Safe(text.Append(" fixed "), string.Join(", ", finding.FixedVersions));
        else text.Append(" no fix");
        text.Append(" finding ").Append(Number(finding.FindingId)).Append('\n');
        if (finding.Advisory.Title is { } title) Safe(text.Append("  "), title).Append('\n');
    }

    // A vulnerability needs no word; malware and withdrawn advisories say so.
    private static StringBuilder Classification(StringBuilder text, SecurityClassification classification) =>
        classification == SecurityClassification.Vulnerability ? text : text.Append(' ').Append(Words(classification));

    private static void Origin(StringBuilder text, SecurityFindingOrigin origin)
    {
        if (origin != SecurityFindingOrigin.Installed) text.Append(' ').Append(FindingOrigin(origin));
    }

    internal static string FindingOrigin(SecurityFindingOrigin origin) => origin switch
    {
        SecurityFindingOrigin.Declared => "declared",
        SecurityFindingOrigin.ActionTag => "action",
        SecurityFindingOrigin.DeclaredRange => "declared range",
        _ => "installed"
    };

    internal static string Directness(bool? direct) => direct switch { true => "direct", false => "transitive", null => "unknown" };

    // " introduced 1.0 fixed 1.2; introduced 2.0 fixed 2.1" as published.
    private static StringBuilder Ranges(StringBuilder text, IReadOnlyList<SecurityAffectedRange> ranges)
    {
        for (var i = 0; i < ranges.Count; i++)
        {
            text.Append(i == 0 ? " " : "; ");
            Safe(text, Range(ranges[i]));
        }

        return text;
    }

    internal static string Range(SecurityAffectedRange range) => string.Join(" ", range.Events.Select(x => $"{Words(x.Kind)} {x.Value}"));

    internal static string AffectedName(SecurityAffectedPackage package) =>
        (package.Ecosystem is { } ecosystem ? PackageNames.Token(ecosystem) : package.OsvEcosystem ?? "unknown") + "/" + (package.Name ?? "unknown");

    private static string Date(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    // Text of several lines: line breaks are kept, carriage returns dropped and other control characters escaped.
    private static StringBuilder SafeLines(StringBuilder text, string value)
    {
        foreach (var line in value.Replace("\r", "", StringComparison.Ordinal).Split('\n'))
            Safe(text, line).Append('\n');
        text.Length--;
        return text;
    }
}
