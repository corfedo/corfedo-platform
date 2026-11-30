using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Corfedo.Tools.Arguments;
using Corfedo.Tools.Catalog;
using Corfedo.Tools.Records;
using Corfedo.Tools.Text;

namespace Corfedo.Tools.Dependencies;

/// <summary>
/// list_dependencies and find_package over the dependency reads. Their items are the lockfiles and manifests the rows come from, at the
/// commit of the build the rows describe; rows of one file share its item.
/// </summary>
internal static class DependencyTools
{
    private const int NameLimit = 20;

    public static async Task<ToolResult> ListAsync(IGateway gateway, ListDependenciesArguments arguments, InvocationAuthority authority,
        CancellationToken cancellationToken)
    {
        var repository = await RepositoryNames.ResolveAsync(gateway, arguments.Repository, RepositoryPermissions.DependenciesRead, authority, cancellationToken);
        var response = await gateway.InvokeAsync(new ListRepositoryDependenciesRequest
        {
            RepositoryId = repository.RepositoryId,
            Query = arguments.Query,
            Cursor = arguments.Continuation,
            Limit = arguments.Limit ?? RecordLimits.DefaultRecords
        }, authority, cancellationToken);

        var files = new Files(repository.RepositoryId, repository.Name, response.Commit);
        var items = response.Rows.Select(x => x.Files.Select(f => files.Of(f.Path)).ToArray()).ToArray();
        var rows = items.SelectMany(x => x).ToArray();

        return new ToolOutput
        {
            ResultCount = response.Rows.Count,
            Items = files.Items,
            Render = keys => ToolText.Dependencies(repository.Name, Revisions.Short(response.Commit), response, files.Cites(rows, keys)),
            Record = refs => new ListDependenciesResult
            {
                Repository = repository.Name,
                Revision = Revisions.Short(response.Commit),
                DependencyState = ToolText.Words(response.State),
                Error = response.Error,
                Gaps = Gaps(response.Gaps),
                SecurityState = response.SecurityState is { } security ? ToolText.Words(security) : null,
                Continuation = response.NextCursor,
                Dependencies = [.. response.Rows.Select((x, i) => new DependencyRecord
                {
                    Package = PackageNames.Token(x.Ecosystem) + "/" + x.Name,
                    Version = x.Text,
                    Origin = x.Origin,
                    Directness = x.Directness,
                    Kind = x.Kind is { } kind ? ToolText.Words(kind) : null,
                    Security = x.Security is { } status ? new()
                    {
                        Check = ToolText.Words(status.Check),
                        Open = status.OpenFindings,
                        Uncertain = status.UncertainFindings,
                        Severity = status.Severity is { } severity && status.OpenFindings + status.UncertainFindings > 0 ? ToolText.Severity(severity) : null,
                        PartialOverlaps = status.PartialOverlaps > 0 ? status.PartialOverlaps : null
                    } : null,
                    Files = [.. x.Files.Select((f, j) => new DependencyFileRecord
                    {
                        Ref = Files.Ref(items[i][j], refs),
                        Path = f.Path,
                        Declared = f.DeclaredReason,
                        Uses = Uses(f.Uses)
                    })]
                })]
            }
        };
    }

    public static async Task<ToolResult> FindAsync(IGateway gateway, FindPackageArguments arguments, InvocationAuthority authority,
        CancellationToken cancellationToken)
    {
        if (PackageArgument.EcosystemAlone(arguments.Package) is { } ecosystem)
            return await EcosystemAsync(gateway, arguments, ecosystem, authority, cancellationToken);
        var package = PackageArgument.Parse(arguments.Package);
        if (package.Ecosystem is null)
        {
            var names = await gateway.InvokeAsync(new CompletePackagesRequest { Prefix = package.Name, Limit = NameLimit }, authority, cancellationToken);
            // One exact name in one ecosystem is the package; otherwise the names let the model choose.
            var exact = names.Suggestions.Where(x => x.Exact || Exact(x, package.Name)).ToArray();
            if (exact.Length != 1) return Names(names);
            package = new() { Ecosystem = exact[0].Ecosystem, Name = exact[0].CanonicalName };
        }

        // A continued page shows only rows, and needs the usage only to find the version's origin.
        if (arguments.Continuation is not null && arguments.Version is null)
            return await RowsAsync(gateway, arguments, package, null, authority, cancellationToken);
        var usage = await gateway.InvokeAsync(new GetPackageUsageRequest { Ecosystem = package.Ecosystem!.Value, Name = package.Name }, authority, cancellationToken);
        if (usage.Versions.Count == 0)
            return Unused(package.Ecosystem.Value, usage, await gateway.InvokeAsync(new CompletePackagesRequest
            {
                Ecosystem = package.Ecosystem,
                Prefix = package.Name,
                Limit = NameLimit
            }, authority, cancellationToken));
        return await RowsAsync(gateway, arguments, package with { Name = usage.CanonicalName }, usage, authority, cancellationToken);
    }

    // The packages of one ecosystem, a page at a time, from the package directory: those with findings first, then by repository count.
    private static async Task<ToolResult> EcosystemAsync(IGateway gateway, FindPackageArguments arguments, DependencyEcosystem ecosystem,
        InvocationAuthority authority, CancellationToken cancellationToken)
    {
        if (arguments.Version is not null)
            throw new OperationFailure(FailureCode.InvalidArgument, "An ecosystem's package list takes no version; give one package as ecosystem/name to select a version.");
        var response = await gateway.InvokeAsync(new ListPackageDirectoryRequest
        {
            Ecosystem = ecosystem,
            Cursor = arguments.Continuation,
            Limit = arguments.Limit ?? RecordLimits.DefaultRecords
        }, authority, cancellationToken);

        return new ToolOutput
        {
            ResultCount = response.Rows.Count,
            Items = [],
            Render = _ => ToolText.PackageList(ecosystem, response),
            Record = _ => new FindPackageResult
            {
                Coverage = Coverage(response.Coverage),
                Total = response.Total,
                Versions = [],
                Rows = [],
                Names = [],
                MoreNames = false,
                Continuation = response.NextCursor,
                Packages = [.. response.Rows.Select(x => new PackageListRecord
                {
                    Package = PackageNames.Token(x.Ecosystem) + "/" + x.CanonicalName,
                    Name = x.Name,
                    Repositories = x.Repositories,
                    Versions = x.Versions,
                    Newest = x.Newest,
                    Open = x.OpenFindings,
                    Uncertain = x.UncertainFindings,
                    Severity = x.Severity is { } severity && x.OpenFindings + x.UncertainFindings > 0 ? ToolText.Severity(severity) : null
                })]
            }
        };
    }

    // The repositories using the package or one of its versions, and where. The continuation pins the list of rows, so a continued page
    // with other arguments fails with Conflict.
    private static async Task<ToolResult> RowsAsync(IGateway gateway, FindPackageArguments arguments, PackageArgument package,
        GetPackageUsageResponse? usage, InvocationAuthority authority, CancellationToken cancellationToken)
    {
        var version = arguments.Version is null ? null : usage!.Versions.FirstOrDefault(x => x.Text == arguments.Version);
        // A version without a recorded use is an answer, not an error: the usage summary and no rows. The analysis records what it could
        // parse and resolve, so a use it skipped would not show.
        var unrecorded = arguments.Version is not null && version is null ? arguments.Version : null;
        var response = unrecorded is not null
            ? new() { Rows = [], Total = 0, Revision = usage!.Revision }
            : await gateway.InvokeAsync(new ListPackageRepositoriesRequest
            {
                Ecosystem = package.Ecosystem!.Value,
                Name = package.Name,
                Origin = version?.Origin,
                Text = version?.Text,
                Revision = usage?.Revision,
                Cursor = arguments.Continuation,
                Limit = arguments.Limit ?? RecordLimits.DefaultRecords
            }, authority, cancellationToken);

        // The cited files of each row, in row order; rows and records refer to them by position.
        var files = new Files();
        var items = response.Rows
            .Select(x => x.Files.Take(ToolText.PackageRowFiles)
                .Select(f => files.Of(x.RepositoryId, x.RepositoryName, x.Commit, f.Path))
                .ToArray())
            .ToArray();
        var rows = items.SelectMany(x => x).ToArray();
        // The usage summary heads the first page only.
        var summary = arguments.Continuation is null ? usage : null;

        return new ToolOutput
        {
            ResultCount = response.Rows.Count,
            Items = files.Items,
            Render = keys => ToolText.Package(package.Ecosystem!.Value, package.Name, summary, response, files.Cites(rows, keys),
                response.NextCursor, unrecorded),
            Record = refs => new FindPackageResult
            {
                Package = package.ToString(),
                UsedBy = summary?.UsingRepositories,
                DeclaredOnly = summary?.DeclaredOnlyRepositories,
                Coverage = summary is null ? null : Coverage(summary.Coverage),
                Versions = [.. (summary?.Versions ?? []).Select(x => new PackageVersionRecord
                {
                    Version = x.Text,
                    Origin = x.Origin,
                    Repositories = x.Repositories,
                    Direct = x.Direct,
                    Transitive = x.Transitive,
                    Unknown = x.Unknown
                })],
                Total = response.Total,
                Names = [],
                MoreNames = false,
                Packages = [],
                Continuation = response.NextCursor,
                Rows = [.. response.Rows.Select((x, i) => new PackageRowRecord
                {
                    Repository = x.RepositoryName,
                    Version = x.Text,
                    Origin = x.Origin,
                    Directness = x.Directness,
                    Kind = x.Kind is { } kind ? ToolText.Words(kind) : null,
                    Files = [.. x.Files.Take(ToolText.PackageRowFiles).Select((f, j) => new PackageFileRecord
                    {
                        Ref = Files.Ref(items[i][j], refs),
                        Path = f.Path,
                        Declared = f.DeclaredReason,
                        Uses = Uses(f.Uses),
                        Findings = Findings(f.Findings),
                        PartialOverlaps = f.PartialOverlaps > 0 ? f.PartialOverlaps : null
                    })],
                    MoreFiles = Math.Max(0, x.Files.Count - ToolText.PackageRowFiles),
                    MoreFindings = Findings([.. x.Files.Skip(ToolText.PackageRowFiles).SelectMany(f => f.Findings)])
                })]
            }
        };
    }

    private static IReadOnlyList<DependencyUseRecord> Uses(IReadOnlyList<RepositoryDependencyUse> uses) =>
        [.. uses.Select(x => new DependencyUseRecord
        {
            Location = x.Location,
            Contexts = x.Contexts,
            Specification = x.Specification is { } s ? ToolText.SpecificationText(s) : null
        })];

    private static IReadOnlyList<PackageFinding> Findings(IReadOnlyList<PackageRowFinding> findings) => [.. findings.Select(x => new PackageFinding
    {
        Advisory = x.AdvisoryId,
        State = x.State,
        Severity = ToolText.Severity(x.Severity),
        Finding = x.FindingId
    })];

    private static bool Exact(PackageSuggestion suggestion, string name) =>
        suggestion.CanonicalName.Equals(name, StringComparison.OrdinalIgnoreCase) || suggestion.DisplayName.Equals(name, StringComparison.OrdinalIgnoreCase);

    private static ToolOutput Names(CompletePackagesResponse names) => new()
    {
        ResultCount = names.Suggestions.Count,
        Items = [],
        Render = _ => ToolText.Packages(names.Suggestions, names.HasMore, names.Coverage),
        Record = _ => new FindPackageResult
        {
            Versions = [],
            Rows = [],
            Packages = [],
            MoreNames = names.HasMore,
            Coverage = names.Suggestions.Count == 0 ? Coverage(names.Coverage) : null,
            Names = [.. names.Suggestions.Select(x => new PackageNameRecord { Package = x.Insertion, Name = x.DisplayName })]
        }
    };

    // A package no analysed repository records: the answer is the coverage, not "unused"; similar names follow.
    private static ToolOutput Unused(DependencyEcosystem ecosystem, GetPackageUsageResponse usage, CompletePackagesResponse similar) => new()
    {
        ResultCount = 0,
        Items = [],
        Render = _ => ToolText.Unused(ecosystem, usage.CanonicalName, usage.Coverage, similar.Suggestions, similar.HasMore),
        Record = _ => new FindPackageResult
        {
            Package = PackageNames.Token(ecosystem) + "/" + usage.CanonicalName,
            UsedBy = 0,
            Coverage = Coverage(usage.Coverage),
            Versions = [],
            Rows = [],
            Packages = [],
            Total = 0,
            MoreNames = similar.HasMore,
            Names = [.. similar.Suggestions.Select(x => new PackageNameRecord { Package = x.Insertion, Name = x.DisplayName })]
        }
    };

    private static CoverageRecord Coverage(DependencyCoverage coverage) => new()
    {
        Analysed = coverage.Analysed,
        Repositories = coverage.Analysed + coverage.NotAnalysed.Sum(x => x.Repositories),
        NotAnalysed = [.. coverage.NotAnalysed.Select(x => new StateCountRecord { State = ToolText.Words(x.State), Repositories = x.Repositories })],
        Gaps = Gaps(coverage.Gaps),
        TransitiveNotRecorded = [.. coverage.TransitiveNotRecorded.Select(PackageNames.Token)]
    };

    private static IReadOnlyList<GapCountRecord> Gaps(IReadOnlyList<DependencyCoverageGapCount> gaps) => [.. gaps.Select(x => new GapCountRecord
    {
        Ecosystem = PackageNames.Token(x.Ecosystem),
        Gap = ToolText.GapWords(x.Kind),
        Files = x.Files,
        Repositories = x.Repositories
    })];

    // The distinct files of a result's rows as Source items; a row of a build without a known commit has no item.
    private sealed class Files(long? repositoryId = null, string? repository = null, string? commit = null)
    {
        private readonly Dictionary<(long, string, string), int> _index = [];
        public List<ToolItem> Items { get; } = [];

        public int? Of(string path) => Of(repositoryId!.Value, repository!, commit, path);

        public int? Of(long repositoryId, string repository, string? commit, string path)
        {
            if (commit is null)
                return null;
            if (_index.TryGetValue((repositoryId, commit, path), out var index))
                return index;

            Items.Add(new()
            {
                Kind = ToolItemKind.Source,
                RepositoryId = repositoryId,
                Repository = repository,
                Revision = commit,
                Path = path
            });
            return _index[(repositoryId, commit, path)] = Items.Count - 1;
        }

        public IReadOnlyList<string?>? Cites(int?[] rows, IReadOnlyList<string>? keys) =>
            keys is null ? null : [.. rows.Select(x => x is { } index ? keys[index] : null)];

        public static string? Ref(int? row, IReadOnlyList<string> refs) => row is { } index ? refs[index] : null;
    }
}
