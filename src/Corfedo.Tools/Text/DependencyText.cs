using System.Text;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Vulnerabilities;

namespace Corfedo.Tools.Text;

// Dependency records in a fixed field order, with a word only where a value is ambiguous (declared, action, at, in, finding). A file carries
// its citation key before its path when the caller assigns keys.
public static partial class ToolText
{
    /// <summary>
    /// The files a find_package row shows. Workflow actions spread over many files per repository, so a page of 50 rows with every file
    /// would carry tens of kilobytes; list_dependencies shows all files of one repository.
    /// </summary>
    internal const int PackageRowFiles = 3;

    /// <summary>
    /// A repository's packages: its header with the serving revision, the dependency and security coverage with the error of a failed
    /// analysis, the gaps that can hide a use (<c>may hide uses: npm 1 files not parsed, 4 manifests without lockfile</c>), then per row a line with the
    /// package, its use count when above one and its findings, and an indented line per file with the uses' locations and contexts:
    /// <c>github-actions/actions/checkout action v4 direct 3 uses in 2 files</c>, <c>  .github/workflows/ci.yml at 12, 30 in jobs build, lint</c>.
    /// </summary>
    /// <param name="cites">Per file of each row in order, the citation key of the file.</param>
    public static string Dependencies(string repository, string? revision, ListRepositoryDependenciesResponse response, IReadOnlyList<string?>? cites)
    {
        var text = new StringBuilder();
        Header(text, repository, revision);
        text.Append("dependencies: ").Append(Words(response.State));
        if (response.Error is { } error) Safe(text.Append(" ("), error).Append(')');
        if (response.SecurityState is { } security) text.Append(", security: ").Append(Words(security));
        text.Append('\n');
        Gaps(text, response.Gaps, false);
        if (response.Rows.Count == 0) text.Append("no dependencies\n");
        var cite = 0;
        foreach (var row in response.Rows)
        {
            Safe(text, PackageNames.Token(row.Ecosystem) + "/" + row.Name);
            Version(text, row.Origin, row.Text, row.Directness, row.Kind);
            Spread(text, row.Files.Sum(x => x.Uses.Count), row.Files.Count);
            if (row.Security is { } status) RowSecurity(text, status);
            text.Append('\n');
            foreach (var file in row.Files)
                FileUses(text, cites?[cite++], file.Path, file.Uses, row.Origin, row.Ecosystem, file.DeclaredReason).Append('\n');
        }

        Continuation(text, response.NextCursor);
        return text.ToString();
    }

    /// <summary>
    /// Which repositories use one package, and where: its versions in use with the repositories using each, the row count, then per
    /// repository, version and kind of use a line with the use count and file count when above one, and an indented line per file with
    /// the uses' locations and contexts and the count of the file's open and uncertain findings with their highest severity:
    /// <c>github.com/acme/api 4.17.20 transitive 2 uses in 2 files</c>, <c>  package-lock.json at node_modules/lodash 2 open high</c>.
    /// A row shows its first <see cref="PackageRowFiles"/> files; one more line counts the rest with their findings, and a closing line
    /// names list_dependencies, which lists every file of one repository. list_security_findings names the findings. A continued page has
    /// no versions. The coverage follows the use count (<see cref="Coverage"/>), and a requested version without a recorded use says so
    /// after the recorded versions, with the repositories that declare the package without an installed version.
    /// </summary>
    /// <param name="cites">Per shown file of each row in order, the citation key of the file.</param>
    /// <param name="unrecorded">The requested version, when no analysed repository records a use of it.</param>
    public static string Package(DependencyEcosystem ecosystem, string name, GetPackageUsageResponse? usage, ListPackageRepositoriesResponse rows,
        IReadOnlyList<string?>? cites, string? continuation, string? unrecorded = null)
    {
        var text = new StringBuilder();
        Safe(text.Append("## "), PackageNames.Token(ecosystem) + "/" + name).Append('\n');
        if (usage is not null)
        {
            // The use count and the analysis coverage are separate lines, so the count is not read as coverage.
            text.Append("used by ").Append(Count(usage.UsingRepositories, "repository", "repositories")).Append('\n');
            Coverage(text, usage.Coverage);
            foreach (var version in usage.Versions)
            {
                Safe(text, version.Text);
                if (version.Origin != PackageOrigin.Installed) text.Append(' ').Append(Words(version.Origin));
                text.Append(" in ").Append(Count(version.Repositories, "repository", "repositories")).Append(" (");
                text.AppendJoin(", ", new[] { (version.Direct, "direct"), (version.Transitive, "transitive"), (version.Unknown, "unknown") }
                    .Where(x => x.Item1 > 0).Select(x => $"{Number(x.Item1)} {x.Item2}"));
                text.Append(")\n");
            }
        }

        if (unrecorded is not null)
        {
            Safe(text.Append("version "), unrecorded).Append(": no recorded use in the analysed repositories");
            if (usage?.DeclaredOnlyRepositories > 0)
                text.Append("; ").Append(Count(usage.DeclaredOnlyRepositories, "repository declares", "repositories declare")).Append(" the package without an installed version");
            text.Append('\n');
        }

        text.Append("rows: ").Append(Number(rows.Total)).Append('\n');
        var cite = 0;
        foreach (var row in rows.Rows)
        {
            Safe(text, row.RepositoryName);
            Version(text, row.Origin, row.Text, row.Directness, row.Kind);
            Spread(text, row.Files.Sum(x => x.Uses.Count), row.Files.Count);
            text.Append('\n');
            foreach (var file in row.Files.Take(PackageRowFiles))
            {
                FileUses(text, cites?[cite++], file.Path, file.Uses, row.Origin, ecosystem, file.DeclaredReason);
                FileFindings(text, file.Findings, file.PartialOverlaps);
                text.Append('\n');
            }

            if (row.Files.Count <= PackageRowFiles) continue;
            text.Append("  … ").Append(Count(row.Files.Count - PackageRowFiles, "more file", "more files"));
            FileFindings(text, [.. row.Files.Skip(PackageRowFiles).SelectMany(x => x.Findings)], row.Files.Skip(PackageRowFiles).Sum(x => x.PartialOverlaps));
            text.Append('\n');
        }

        if (rows.Rows.Any(x => x.Files.Count > PackageRowFiles))
            Safe(text.Append("list_dependencies with a repository and query "), name).Append(" lists all its files\n");
        Continuation(text, continuation);
        return text.ToString();
    }

    /// <summary>
    /// The packages of one ecosystem: the package count over all pages and the analysed repositories, then a line per package with its
    /// repository count, its version count, its newest versions (an ellipsis when more are in use; an empty declared requirement is any
    /// version) and its open and uncertain findings with their highest severity:
    /// <c>terraform/registry.terraform.io/hashicorp/aws in 5 repositories, 10 versions: 5.39.1, 5.22.0, 4.15.1 … 2 open high</c>.
    /// </summary>
    public static string PackageList(DependencyEcosystem ecosystem, ListPackageDirectoryResponse packages)
    {
        var text = new StringBuilder();
        text.Append("## ").Append(PackageNames.Token(ecosystem)).Append(" packages\n");
        text.Append("packages: ").Append(Number(packages.Total)).Append('\n');
        Coverage(text, packages.Coverage);
        foreach (var package in packages.Rows)
        {
            Safe(text, PackageNames.Token(package.Ecosystem) + "/" + package.CanonicalName);
            if (!package.Name.Equals(package.CanonicalName, StringComparison.Ordinal))
                Safe(text.Append(" ("), package.Name).Append(')');
            text.Append(" in ").Append(Count(package.Repositories, "repository", "repositories")).Append(", ").Append(Count(package.Versions, "version", "versions"));
            if (package.Newest.Count > 0)
                Safe(text.Append(": "), string.Join(", ", package.Newest.Select(x => x.Length == 0 ? "any version" : x)));
            if (package.Versions > package.Newest.Count) text.Append(" …");
            var counted = (package.OpenFindings ?? 0) + (package.UncertainFindings ?? 0);
            if (package.OpenFindings > 0)
                text.Append(' ').Append(Number(package.OpenFindings.Value)).Append(" open");
            if (package.UncertainFindings > 0)
                text.Append(' ').Append(Number(package.UncertainFindings.Value)).Append(" uncertain");
            if (counted > 0 && package.Severity is { } severity) text.Append(' ').Append(Severity(severity));
            text.Append('\n');
        }

        Continuation(text, packages.NextCursor);
        return text.ToString();
    }

    /// <summary>
    /// Package names as ecosystem/name, with the name as files write it when it differs. Without a name, the coverage the names come
    /// from follows, so no match is not read as no use.
    /// </summary>
    public static string Packages(IReadOnlyList<PackageSuggestion> packages, bool more, DependencyCoverage coverage)
    {
        var text = new StringBuilder();
        if (packages.Count == 0)
        {
            text.Append("no package name matches in the analysed repositories\n");
            Coverage(text, coverage);
        }

        foreach (var package in packages)
        {
            Safe(text, package.Insertion);
            if (!package.DisplayName.Equals(package.CanonicalName, StringComparison.Ordinal))
                Safe(text.Append(" ("), package.DisplayName).Append(')');
            text.Append('\n');
        }

        if (more) text.Append("more names follow; write more of the name\n");
        return text.ToString();
    }

    /// <summary>
    /// A package with no recorded use: the coverage that limits the answer, then the similar names.
    /// <c>no recorded use in the analysed repositories</c>, <c>analysed: 4 of 27 repositories</c>, <c>not analysed: 23 failed</c>.
    /// </summary>
    public static string Unused(DependencyEcosystem ecosystem, string name, DependencyCoverage coverage, IReadOnlyList<PackageSuggestion> similar, bool more)
    {
        var text = new StringBuilder();
        Safe(text.Append("## "), PackageNames.Token(ecosystem) + "/" + name).Append('\n');
        text.Append("no recorded use in the analysed repositories\n");
        Coverage(text, coverage);
        if (similar.Count > 0)
            Safe(text.Append("similar names: "), string.Join(", ", similar.Select(x => x.Insertion))).Append(more ? " …\n" : "\n");
        return text.ToString();
    }

    /// <summary>
    /// The coverage that limits a dependency answer: the analysed repositories of the total, the others by state, the gaps that can
    /// hide a use and the ecosystems whose transitive uses are never recorded.
    /// <c>analysed: 480 of 489 repositories</c>, <c>not analysed: 4 failed, 5 not indexed</c>,
    /// <c>may hide uses: npm 7 files not parsed in 3 repositories, 59 manifests without lockfile in 21 repositories</c>,
    /// <c>transitive uses not recorded: maven has no lockfile</c>.
    /// </summary>
    internal static void Coverage(StringBuilder text, DependencyCoverage coverage)
    {
        text.Append("analysed: ").Append(Number(coverage.Analysed)).Append(" of ")
            .Append(Count(coverage.Analysed + coverage.NotAnalysed.Sum(x => x.Repositories), "repository", "repositories")).Append('\n');
        if (coverage.NotAnalysed.Where(x => x.Repositories > 0).ToArray() is { Length: > 0 } notAnalysed)
            text.Append("not analysed: ").AppendJoin(", ", notAnalysed.Select(x => $"{Number(x.Repositories)} {Words(x.State)}")).Append('\n');
        Gaps(text, coverage.Gaps, true);
        foreach (var ecosystem in coverage.TransitiveNotRecorded)
            text.Append("transitive uses not recorded: ").Append(PackageNames.Token(ecosystem)).Append(" has no lockfile\n");
    }

    // "may hide uses: npm 7 files not parsed in 3 repositories; nuget 4 manifests without lockfile in 2 repositories", without the
    // repository counts for one repository.
    private static void Gaps(StringBuilder text, IReadOnlyList<DependencyCoverageGapCount> gaps, bool repositories)
    {
        if (gaps.Count == 0) return;
        text.Append("may hide uses: ").AppendJoin("; ", gaps.GroupBy(x => x.Ecosystem).Select(g => PackageNames.Token(g.Key) + " " + string.Join(", ",
            g.Select(x => $"{Number(x.Files)} {GapWords(x.Kind)}" + (repositories ? " in " + Count(x.Repositories, "repository", "repositories") : ""))))).Append('\n');
    }

    internal static string GapWords(DependencyCoverageGap gap) => gap switch
    {
        DependencyCoverageGap.FilesNotParsed => "files not parsed",
        DependencyCoverageGap.ManifestsWithoutLockfile => "manifests without lockfile",
        _ => "manifests no lockfile names"
    };

    // " declared ^4.17.0 direct dev": the origin unless installed, the version, the directness and the kind when stated.
    private static void Version(StringBuilder text, PackageOrigin origin, string version, DependencyDirectness directness, DependencyKind? kind)
    {
        if (origin != PackageOrigin.Installed) text.Append(' ').Append(Words(origin));
        Safe(text.Append(' '), version).Append(' ').Append(Words(directness));
        if (kind is { } stated) text.Append(' ').Append(Words(stated));
    }

    // " 3 uses in 2 files": the use count and the file count, each when above one.
    private static void Spread(StringBuilder text, int uses, int files)
    {
        if (uses > 1) text.Append(' ').Append(Count(uses, "use", "uses"));
        if (files > 1) text.Append(" in ").Append(Count(files, "file", "files"));
    }

    // "  [c1] package-lock.json at node_modules/a, node_modules/b only in net8.0": a file with its uses' locations and contexts. A declared
    // file adds why its uses have no installed version before their specifications: "  packages/a/package.json (not matched to a lockfile)".
    private static StringBuilder FileUses(StringBuilder text, string? cite, string path, IReadOnlyList<RepositoryDependencyUse> uses, PackageOrigin origin,
        DependencyEcosystem ecosystem, DeclaredReason? reason)
    {
        Safe(Cite(text.Append("  "), cite), path);
        string[] locations = [.. uses.Select(x => x.Location).OfType<string>()];
        if (locations.Length > 0) Safe(text.Append(" at "), string.Join(", ", locations));
        Contexts(text, origin, ecosystem, uses);
        string[] notes = [.. (reason is { } r && DeclaredWords(r) is { } words ? [words] : Array.Empty<string>())
            .Concat(uses.Select(x => x.Specification is { } s ? SpecificationText(s) : null).OfType<string>().Distinct(StringComparer.Ordinal))];
        if (notes.Length > 0) Safe(text.Append(" ("), string.Join("; ", notes)).Append(')');
        return text;
    }

    // Why a declared use has no installed version, as the browser words it; an ecosystem without a lockfile format needs no words.
    internal static string? DeclaredWords(DeclaredReason reason) => reason switch
    {
        DeclaredReason.NoLockfile => "no lockfile",
        DeclaredReason.NotMatchedToLockfile => "not matched to a lockfile",
        DeclaredReason.NotResolved => "not resolved in the lockfile",
        _ => null
    };

    // The contexts of a file's uses: " in jobs build, lint" for actions, " in stage build" for images, " only in net8.0" for installed
    // packages limited to some of the lockfile's contexts. An installed use in every context leaves the file unlimited.
    private static void Contexts(StringBuilder text, PackageOrigin origin, DependencyEcosystem ecosystem, IReadOnlyList<RepositoryDependencyUse> uses)
    {
        if (origin == PackageOrigin.Installed && uses.Any(x => x.Contexts.Count == 0)) return;
        string[] contexts = [.. uses.SelectMany(x => x.Contexts).Distinct(StringComparer.Ordinal)];
        if (contexts.Length == 0) return;
        text.Append(origin == PackageOrigin.Installed ? " only in " : ecosystem switch
        {
            DependencyEcosystem.GithubActions => contexts.Length == 1 ? " in job " : " in jobs ",
            DependencyEcosystem.Docker => contexts.Length == 1 ? " in stage " : " in stages ",
            _ => " in "
        });

        Safe(text, string.Join(", ", contexts));
    }

    // " 12 open 1 uncertain high": dismissed findings are not counted, as in list_dependencies. A declared range without findings
    // that advisories partly affect: " range allows affected versions".
    private static void FileFindings(StringBuilder text, IReadOnlyList<PackageRowFinding> findings, long partialOverlaps)
    {
        PackageRowFinding[] counted = [.. findings.Where(x => x.State is SecurityFindingState.Open or SecurityFindingState.Uncertain)];
        if (counted.Length == 0 && partialOverlaps > 0) text.Append(PartlyAffected);
        if (counted.Length == 0) return;
        var open = counted.Count(x => x.State == SecurityFindingState.Open);
        if (open > 0) text.Append(' ').Append(Number(open)).Append(" open");
        if (counted.Length > open)
            text.Append(' ').Append(Number(counted.Length - open)).Append(" uncertain");
        text.Append(' ').Append(Severity(counted.Select(x => x.Severity).MaxBy(SeverityRank)));
    }

    private const string PartlyAffected = " range allows affected versions";

    private static void RowSecurity(StringBuilder text, RepositoryDependencySecurity status)
    {
        if (status.Check != AdvisoryCheck.Checked)
        {
            text.Append(" not checked: ").Append(NotChecked(status.Check));
            return;
        }

        if (status.OpenFindings + status.UncertainFindings == 0 && status.PartialOverlaps > 0)
            text.Append(PartlyAffected);
        if (status.OpenFindings > 0) text.Append(' ').Append(Number(status.OpenFindings)).Append(" open");
        if (status.UncertainFindings > 0)
            text.Append(' ').Append(Number(status.UncertainFindings)).Append(" uncertain");
        if (status.Severity is { } severity && status.OpenFindings + status.UncertainFindings > 0)
            text.Append(' ').Append(Severity(severity));
    }

    // Why advisories are not matched against a row, worded as the browser's coverage details.
    private static string NotChecked(AdvisoryCheck check) => check switch
    {
        AdvisoryCheck.UnsupportedEcosystem => "no advisory source for the ecosystem",
        AdvisoryCheck.OtherRegistry => "from a registry advisories do not cover",
        AdvisoryCheck.GitOrUrlSource => "git or URL source without a release version",
        AdvisoryCheck.CommitOrDigestPin => "pinned to a commit or digest",
        AdvisoryCheck.SymbolicReference => "referenced by a branch or other name",
        AdvisoryCheck.NoVersion => "no version",
        AdvisoryCheck.DeclaredRange => "a range no lockfile resolves",
        AdvisoryCheck.UnresolvedVersionProperty => "version set by a property the repository does not define",
        AdvisoryCheck.CatalogAlias => "version from a version catalog",
        AdvisoryCheck.ManagedOutsideCheckout => "version managed outside the repository",
        AdvisoryCheck.NotRecordedByLockfile => "its lockfile does not record a version",
        AdvisoryCheck.UnclassifiedConstraint => "version in a form that is not checked",
        _ => Words(check)
    };

    private static string Count(long count, string one, string many) => $"{Number(count)} {(count == 1 ? one : many)}";

    // Enum names as lower-case words: NotIndexed is "not indexed".
    internal static string Words<T>(T value) where T : struct, Enum =>
        string.Concat(value.ToString().Select((c, i) => char.IsUpper(c) && i > 0 ? " " + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));

    // Critical first; not calculated and unknown last.
    private static int SeverityRank(SecuritySeverity severity) => severity switch
    {
        SecuritySeverity.Critical => 5, SecuritySeverity.High => 4, SecuritySeverity.Medium => 3, SecuritySeverity.Low => 2, SecuritySeverity.None => 1, _ => 0
    };

    // Not calculated (a CVSS v4 or v2 vector only) reads as unknown, as the browser shows it.
    internal static string Severity(SecuritySeverity severity) => severity == SecuritySeverity.NotCalculated ? "unknown" : Words(severity);
}
