using System.Data;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Intelligence.Vulnerabilities;
using Corfedo.Intelligence.Vulnerabilities.Reads;
using Microsoft.EntityFrameworkCore;
using Evidence = Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Dependencies.Packages;

/// <summary>
/// The versions of a package in use among the permitted repositories' applied serving builds: installed versions,
/// declared constraints and action refs, each with its repository count split by strongest directness, and the using,
/// analysed and security-readable repository counts.
/// </summary>
public sealed class GetPackageUsageHandler(CorfedoDbContext db, IApplicationAccess access, ICurrentActor actor)
    : IOperationHandler<GetPackageUsageRequest, GetPackageUsageResponse>
{
    public ValueTask<GetPackageUsageResponse> Handle(GetPackageUsageRequest request, CancellationToken cancellationToken) =>
        DependencyDeadline.RunAsync(DependencyDeadline.Read, cancellationToken, async ct =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            var scope = await DependencyScope.LoadAsync(db, access, actor.TenantId, RepositoryPermissions.DependenciesRead, ct);
            var canonical = PackageEcosystems.CanonicalName((Evidence.DependencyEcosystem)request.Ecosystem, request.Name);
            var rows = await PackageUsageRows.LoadAsync(db, scope, request.Ecosystem, canonical, null, null, ct);
            var versions = rows.GroupBy(x => (x.Origin, x.Text, Subject: x.Subject ?? x.Text)).Select(g =>
            {
                var strongest = g.GroupBy(x => x.RepositoryId).Select(r => r.Min(x => x.Directness)).ToArray();
                return new PackageUsageVersion
                {
                    Origin = g.Key.Origin, Text = g.Key.Text, Subject = g.Key.Subject, Repositories = strongest.Length,
                    Direct = strongest.LongCount(x => x == DependencyDirectness.Direct), Transitive = strongest.LongCount(x => x == DependencyDirectness.Transitive),
                    Unknown = strongest.LongCount(x => x == DependencyDirectness.Unknown), Instances = g.LongCount(),
                    SourceKinds = [.. g.Select(x => x.SourceKind).Distinct().OrderBy(x => x is null ? -1 : (int)x)]
                };
            }).ToArray();
            var order = VersionOrder.NewestFirst(request.Ecosystem, versions.Where(x => x.Origin == PackageOrigin.Installed).Select(x => x.Text));
            long[] users = [.. rows.Select(x => x.RepositoryId).Distinct()];
            return new GetPackageUsageResponse
            {
                CanonicalName = canonical, Coverage = await DependencyCoverageRead.OfScopeAsync(db, scope, request.Ecosystem, ct), Revision = scope.Revision,
                UsingRepositories = users.Length,
                DeclaredOnlyRepositories = rows.GroupBy(x => x.RepositoryId).LongCount(g => g.All(x => x.Origin == PackageOrigin.Declared)),
                SecurityReadableRepositories = users.LongCount(x => scope.Repositories[x].Permissions.HasFlag(RepositoryPermissions.SecurityRead)),
                AdvisoriesSupported = VulnerabilityEcosystems.Of((Evidence.DependencyEcosystem)request.Ecosystem) is not null,
                Versions = [.. versions.OrderBy(x => x.Origin).ThenBy(x => x.Origin == PackageOrigin.Installed ? order[x.Text] : 0)
                    .ThenBy(x => x.Text, StringComparer.Ordinal).ThenBy(x => x.Subject, StringComparer.Ordinal)]
            };
        });
}

/// <summary>
/// Which repositories use a package, or one of its versions, constraints or refs, and where. The usage rows are grouped by
/// repository, version and kind of use (origin and directness) in repository name order and paged by a <see cref="ListCursor"/>
/// over the groups. A request with the usage revision fails with Conflict when it changed. The contexts of the page's uses are
/// read for the page only; files of repositories with SecurityRead carry the unresolved findings of their uses' subjects.
/// </summary>
public sealed class ListPackageRepositoriesHandler(CorfedoDbContext db, IApplicationAccess access, ICurrentActor actor)
    : IOperationHandler<ListPackageRepositoriesRequest, ListPackageRepositoriesResponse>
{
    public ValueTask<ListPackageRepositoriesResponse> Handle(ListPackageRepositoriesRequest request, CancellationToken cancellationToken) =>
        DependencyDeadline.RunAsync(DependencyDeadline.Read, cancellationToken, async ct =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            var scope = await DependencyScope.LoadAsync(db, access, actor.TenantId, RepositoryPermissions.DependenciesRead, ct);
            DependencyScope.Check(request.Revision, scope.Revision, "The repositories or their serving builds changed. Restart from the first page.");
            var canonical = PackageEcosystems.CanonicalName((Evidence.DependencyEcosystem)request.Ecosystem, request.Name);
            var groups = (await PackageUsageRows.LoadAsync(db, scope, request.Ecosystem, canonical, request.Origin, request.Text, ct))
                .Where(x => request.Origin is null || x.Origin == request.Origin && x.Text == request.Text)
                .GroupBy(x => (x.RepositoryId, x.Key.BuildId, x.Origin, x.Text, x.Directness))
                .Select(x => (x.Key, Name: scope.Repositories[x.Key.RepositoryId].Name, Uses: x.OrderBy(u => u.Key, UsageKey.Comparer).ToArray()))
                .OrderBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Key.RepositoryId).ThenBy(x => x.Key.Origin)
                .ThenBy(x => x.Key.Text, StringComparer.Ordinal).ThenBy(x => x.Key.Directness).ToArray();
            var pin = ListCursor.Pin(groups.Select(x => string.Join('\0', x.Key.RepositoryId, x.Key.BuildId, x.Key.Origin, x.Key.Text, x.Key.Directness)));
            var after = ListCursor.Position(request.Cursor, DependencyListing.PackageRepositories, pin, groups.Length);
            var page = groups.Skip(after).Take(request.Limit).ToArray();
            UsageRow[] uses = [.. page.SelectMany(x => x.Uses)];
            var findings = await FindingsAsync(scope, request.Ecosystem, canonical, uses, ct);
            var overlaps = await RangeOverlaps.OfPackageAsync(db, [.. uses.Where(x => x.Range).Select(x => x.RepositoryId).Distinct()
                .Where(x => scope.Repositories[x].Permissions.HasFlag(RepositoryPermissions.SecurityRead))], (Evidence.DependencyEcosystem)request.Ecosystem, canonical, ct);
            var rowUses = await UsesAsync(uses, ct);
            Guid[] builds = [.. page.Select(x => x.Key.BuildId).Distinct()];
            var commits = await db.IndexBuilds.AsNoTracking().Where(x => builds.Contains(x.BuildId)).ToDictionaryAsync(x => x.BuildId, x => x.PinnedCommit, ct);
            return new ListPackageRepositoriesResponse
            {
                Total = groups.Length, Revision = scope.Revision,
                NextCursor = ListCursor.Next(DependencyListing.PackageRepositories, pin, after + page.Length, groups.Length),
                Rows = [.. page.Select(x => new PackageRepositoryRow
                {
                    RepositoryId = x.Key.RepositoryId, RepositoryName = x.Name, BuildId = x.Key.BuildId, Commit = commits.GetValueOrDefault(x.Key.BuildId),
                    Origin = x.Key.Origin, Text = x.Key.Text, Directness = x.Key.Directness, Kind = x.Uses[0].Kind,
                    Files = [.. x.Uses.GroupBy(u => u.Key.Path, StringComparer.Ordinal).Select(file => new PackageRepositoryFile
                    {
                        Path = file.Key, Kind = file.First().FileKind, DeclaredReason = file.First().DeclaredReason,
                        Uses = [.. file.Select(u => rowUses[u])],
                        Findings = [.. file.Select(u => u.Subject).OfType<string>().Distinct(StringComparer.Ordinal)
                            .SelectMany(subject => findings[(x.Key.RepositoryId, file.Key, x.Key.Origin, subject)]).OrderBy(f => f.FindingId)],
                        PartialOverlaps = file.Where(u => u.Range).Select(u => u.Subject!).Distinct(StringComparer.Ordinal)
                            .Sum(subject => overlaps.GetValueOrDefault((x.Key.RepositoryId, file.Key, subject)))
                    })]
                })]
            };
        });

    // Each use as a row of its file: the lockfile contexts of an installed instance; the context and specification of a requirement.
    private async Task<Dictionary<UsageRow, RepositoryDependencyUse>> UsesAsync(UsageRow[] uses, CancellationToken cancellationToken)
    {
        var installed = uses.Where(x => x.Origin == PackageOrigin.Installed).ToArray();
        var declared = uses.Where(x => x.Origin != PackageOrigin.Installed).ToArray();
        var packageContexts = await DependencyRows.PackageContextsAsync(db, installed.Select(x => (x.Key.BuildId, x.Key.Ordinal)), cancellationToken);
        var requirements = await DependencyRows.RequirementsAsync(db, declared.Select(x => (x.Key.BuildId, x.Key.Ordinal)), cancellationToken);
        var files = await FileContexts.LoadAsync(db, uses.Select(x => (x.Key.BuildId, x.FileOrdinal)), cancellationToken);
        FileContexts File(UsageRow use) => files.GetValueOrDefault((use.Key.BuildId, use.FileOrdinal), FileContexts.None);
        return uses.ToDictionary(x => x, x =>
        {
            if (x.Origin == PackageOrigin.Installed)
                return new RepositoryDependencyUse { Location = x.Key.Location, Ordinal = x.Key.Ordinal,
                    Contexts = File(x).Limited(packageContexts[(x.Key.BuildId, x.Key.Ordinal)]) };
            var requirement = requirements[(x.Key.BuildId, x.Key.Ordinal)];
            return new RepositoryDependencyUse
            {
                Location = x.Key.Location, Ordinal = x.Key.Ordinal,
                Contexts = requirement.ContextOrdinal is { } context ? [File(x).Name(context)] : [], Specification = DependencyReads.Specification(requirement)
            };
        });
    }

    // A finding's subject and evidence file identify the uses it belongs to.
    private async Task<ILookup<(long RepositoryId, string Path, PackageOrigin Origin, string Subject), PackageRowFinding>> FindingsAsync(
        DependencyScope scope, DependencyEcosystem ecosystem, string canonical, UsageRow[] uses, CancellationToken cancellationToken)
    {
        long[] readable = [.. uses.Select(x => x.RepositoryId).Distinct().Where(x => scope.Repositories[x].Permissions.HasFlag(RepositoryPermissions.SecurityRead))];
        var value = (Evidence.DependencyEcosystem)ecosystem;
        var rows = readable.Length == 0 ? [] : await (
            from f in db.VulnerabilityFindings.AsNoTracking()
            where readable.Contains(f.RepositoryId) && f.Ecosystem == value && f.CanonicalName == canonical && f.Detection != Evidence.VulnerabilityDetection.Resolved
            join g in db.AdvisoryGroups on f.GroupId equals g.GroupId
            orderby f.FindingId
            select new { Finding = f, g.DisplayId }).ToArrayAsync(cancellationToken);
        return rows.ToLookup(x => (x.Finding.RepositoryId, x.Finding.ManifestPath, x.Finding.Origin switch
            {
                Evidence.VulnerabilityOrigin.Installed => PackageOrigin.Installed,
                Evidence.VulnerabilityOrigin.ActionTag => PackageOrigin.Action,
                _ => PackageOrigin.Declared
            }, x.Finding.Subject),
            x => new PackageRowFinding
            {
                FindingId = x.Finding.FindingId, State = SecurityReadModel.State(x.Finding), AdvisoryId = x.DisplayId,
                Severity = SecurityReadModel.FromRank(x.Finding.SeverityRank)
            });
    }
}

/// <summary>One installed instance or shown root requirement of a package, with its directness and usage text.</summary>
internal sealed record UsageRow
{
    public required PackageOrigin Origin { get; init; }
    public required string Text { get; init; }
    // The finding subject the use joins on; null for a declared range of an ecosystem whose ranges are not evaluated.
    public required string? Subject { get; init; }
    // Whether the subject is a declared range, which also joins its partial overlaps.
    public bool Range { get; init; }
    public required long RepositoryId { get; init; }
    public required DependencyDirectness Directness { get; init; }
    public DependencySourceKind? SourceKind { get; init; }
    public DependencyKind? Kind { get; init; }
    public required int FileOrdinal { get; init; }
    public required DependencyFileKind FileKind { get; init; }
    // Set exactly for a declared use.
    public DeclaredReason? DeclaredReason { get; init; }
    public required UsageKey Key { get; init; }
}

/// <summary>The unique order of usage rows: repository name and ID, path, location, build, then the row's ordinal.</summary>
internal sealed record UsageKey
{
    public required string RepositoryName { get; init; }
    public required long RepositoryId { get; init; }
    public required string Path { get; init; }
    public string? Location { get; init; }
    public required Guid BuildId { get; init; }
    public required int Ordinal { get; init; }

    public static readonly IComparer<UsageKey> Comparer = Comparer<UsageKey>.Create((x, y) =>
    {
        var c = string.CompareOrdinal(x.RepositoryName, y.RepositoryName);
        if (c == 0) c = x.RepositoryId.CompareTo(y.RepositoryId);
        if (c == 0) c = string.CompareOrdinal(x.Path, y.Path);
        if (c == 0) c = (x.Location, y.Location) switch { (null, null) => 0, (null, _) => -1, (_, null) => 1, _ => string.CompareOrdinal(x.Location, y.Location) };
        if (c == 0) c = x.BuildId.CompareTo(y.BuildId);
        return c != 0 ? c : x.Ordinal.CompareTo(y.Ordinal);
    });
}

internal static class PackageUsageRows
{
    /// <summary>
    /// Installed instances and shown root requirements of a package across the scope's builds; with an origin, only the
    /// rows of that origin and text are read.
    /// </summary>
    public static async Task<UsageRow[]> LoadAsync(CorfedoDbContext db, DependencyScope scope, DependencyEcosystem ecosystem, string canonical,
        PackageOrigin? origin, string? text, CancellationToken cancellationToken)
    {
        var installed = origin is null or PackageOrigin.Installed
            ? await DependencyRows.InstalledAsync(db, scope, ecosystem, canonical, text, cancellationToken) : [];
        var requirements = origin is null or PackageOrigin.Declared or PackageOrigin.Action
            ? await DependencyRows.RootRequirementsAsync(db, scope, ecosystem, canonical, text, cancellationToken) : [];
        var files = await DependencyRows.FilesAsync(db, installed.Select(x => (x.BuildId, x.FileOrdinal)).Concat(requirements.Select(x => (x.BuildId, x.FileOrdinal))),
            cancellationToken);
        var declared = DependencyRows.Declared(requirements);
        UsageKey Key(Guid build, int file, string? location, int ordinal)
        {
            var repository = scope.ByBuild[build];
            return new() { RepositoryName = repository.Name, RepositoryId = repository.RepositoryId, Path = files[(build, file)].Path,
                Location = location, BuildId = build, Ordinal = ordinal };
        }
        return
        [
            .. installed.Select(x => new UsageRow
            {
                Origin = PackageOrigin.Installed, Text = x.Version, RepositoryId = scope.ByBuild[x.BuildId].RepositoryId,
                Subject = x.Version,
                Directness = (DependencyDirectness)x.Directness, SourceKind = (DependencySourceKind?)x.SourceKind, Kind = (DependencyKind?)x.Kind,
                FileOrdinal = x.FileOrdinal, FileKind = (DependencyFileKind)files[(x.BuildId, x.FileOrdinal)].Kind,
                Key = Key(x.BuildId, x.FileOrdinal, x.Location, x.PackageOrdinal)
            }),
            .. declared.Select(x => new UsageRow
            {
                Origin = x.Origin, Text = x.Row.EffectiveConstraint, RepositoryId = scope.ByBuild[x.Row.BuildId].RepositoryId,
                Subject = DependencyRows.Declared(x.Row)?.Subject, Range = DependencyRows.Declared(x.Row)?.Origin == Evidence.VulnerabilityOrigin.DeclaredRange,
                Directness = DependencyDirectness.Direct, SourceKind = (DependencySourceKind?)x.Row.SourceKind, Kind = (DependencyKind?)x.Row.Kind,
                FileOrdinal = x.Row.FileOrdinal, FileKind = (DependencyFileKind)files[(x.Row.BuildId, x.Row.FileOrdinal)].Kind,
                DeclaredReason = x.Origin == PackageOrigin.Declared ? DependencyRows.Reason(files[(x.Row.BuildId, x.Row.FileOrdinal)]) : null,
                Key = Key(x.Row.BuildId, x.Row.FileOrdinal, null, x.Row.RequirementOrdinal)
            })
        ];
    }
}

/// <summary>Versions newest first by the ecosystem's comparer; unparsable versions and ecosystems without one follow in textual order.</summary>
internal static class VersionOrder
{
    public static Dictionary<string, int> NewestFirst(DependencyEcosystem ecosystem, IEnumerable<string> versions)
    {
        var scheme = PackageEcosystems.Of((Evidence.DependencyEcosystem)ecosystem).Order;
        var distinct = versions.Distinct(StringComparer.Ordinal).Select(x => (Text: x, Parsed: scheme?.Parse(x))).ToArray();
        var parsed = distinct.Where(x => x.Parsed is not null).ToArray();
        Array.Sort(parsed, (x, y) => scheme!.Compare(y.Parsed!, x.Parsed!) is var c && c != 0 ? c : string.CompareOrdinal(x.Text, y.Text));
        return parsed.Select(x => x.Text).Concat(distinct.Where(x => x.Parsed is null).Select(x => x.Text).Order(StringComparer.Ordinal))
            .Select((x, i) => (x, i)).ToDictionary(x => x.x, x => x.i, StringComparer.Ordinal);
    }
}

/// <summary>
/// The root requirement shared by the most permitted repositories, counted once per serving build, for the search page's
/// package example.
/// </summary>
public sealed class GetMostUsedPackageHandler(CorfedoDbContext db, IApplicationAccess access, ICurrentActor actor)
    : IOperationHandler<GetMostUsedPackageRequest, GetMostUsedPackageResponse>
{
    private sealed record UsedRow
    {
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
        public string Name { get; init; } = "";
        public long Repositories { get; init; }
    }

    public ValueTask<GetMostUsedPackageResponse> Handle(GetMostUsedPackageRequest request, CancellationToken cancellationToken) =>
        DependencyDeadline.RunAsync(DependencyDeadline.Completion, cancellationToken, async ct =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            var scope = await DependencyScope.LoadAsync(db, access, actor.TenantId, RepositoryPermissions.DependenciesRead | RepositoryPermissions.CodeRead, ct);
            if (scope.Builds.Length == 0) return new GetMostUsedPackageResponse();
            var actions = (int)Evidence.DependencyEcosystem.GithubActions;
            var row = (await db.Database.SqlQuery<UsedRow>($"""
                SELECT r."Ecosystem", r."CanonicalName", min(r."Name") AS "Name", count(DISTINCT r."BuildId") AS "Repositories"
                FROM intelligence.dependency_requirements r
                WHERE r."TenantId" = {scope.TenantId} AND r."BuildId" = ANY({scope.Builds}) AND r."FromPackageOrdinal" IS NULL
                    AND r."Ecosystem" <> {actions}
                GROUP BY r."Ecosystem", r."CanonicalName"
                ORDER BY "Repositories" DESC, r."Ecosystem", r."CanonicalName" COLLATE "C"
                LIMIT 1
                """).ToArrayAsync(ct)).SingleOrDefault();
            if (row is null) return new GetMostUsedPackageResponse();
            var ecosystem = (DependencyEcosystem)row.Ecosystem;
            return new GetMostUsedPackageResponse { Repositories = row.Repositories, Package = new()
            {
                Ecosystem = ecosystem, CanonicalName = row.CanonicalName, DisplayName = row.Name,
                Insertion = $"{PackageNames.Token(ecosystem)}/{row.CanonicalName}"
            } };
        });
}

/// <summary>
/// Package name and version completion over the applied serving builds of permitted repositories. Names come from two
/// skip scans over the folded name indexes (installed packages and root requirements); each step probes the next folded
/// name under the prefix and keeps only the exact names a permitted serving build evidences.
/// </summary>
public sealed class CompletePackagesHandler(CorfedoDbContext db, IApplicationAccess access, ICurrentActor actor)
    : IOperationHandler<CompletePackagesRequest, CompletePackagesResponse>
{
    private sealed record NameRow
    {
        public string Key { get; init; } = "";
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
        public string Name { get; init; } = "";
    }

    private sealed record VersionRow
    {
        public string Version { get; init; } = "";
        public string Name { get; init; } = "";
    }

    public ValueTask<CompletePackagesResponse> Handle(CompletePackagesRequest request, CancellationToken cancellationToken) =>
        DependencyDeadline.RunAsync(DependencyDeadline.Completion, cancellationToken, async ct =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            var required = request.Purpose == CompletionPurpose.SearchScope
                ? RepositoryPermissions.DependenciesRead | RepositoryPermissions.CodeRead : RepositoryPermissions.DependenciesRead;
            var scope = await DependencyScope.LoadAsync(db, access, actor.TenantId, required, ct);
            var coverage = await DependencyCoverageRead.OfScopeAsync(db, scope, request.Ecosystem, ct);
            if (scope.Builds.Length == 0) return new CompletePackagesResponse { Suggestions = [], HasMore = false, Coverage = coverage };
            return request.Prefix is { } prefix ? await NamesAsync(scope, coverage, request.Ecosystem, prefix, request.Limit, ct)
                : request.Name is null ? await MostUsedAsync(scope, coverage, request.Ecosystem!.Value, request.Limit, ct)
                : await VersionsAsync(scope, coverage, request.Ecosystem!.Value, request.Name, request.VersionPrefix!, request.Limit, ct);
        });

    private sealed record UsedRow
    {
        public string CanonicalName { get; init; } = "";
        public string Name { get; init; } = "";
        public long Repositories { get; init; }
    }

    // The ecosystem's root requirements, counted once per serving build, most used first. Local rows are repository
    // structure, not packages, as in the usage reads.
    private async Task<CompletePackagesResponse> MostUsedAsync(DependencyScope scope, DependencyCoverage coverage, DependencyEcosystem ecosystem, int limit, CancellationToken ct)
    {
        var take = limit + 1;
        const short local = (short)Evidence.DependencySourceKind.Local;
        var rows = await db.Database.SqlQuery<UsedRow>($"""
            SELECT r."CanonicalName", min(r."Name") AS "Name", count(DISTINCT r."BuildId") AS "Repositories"
            FROM intelligence.dependency_requirements r
            WHERE r."TenantId" = {scope.TenantId} AND r."BuildId" = ANY({scope.Builds}) AND r."FromPackageOrdinal" IS NULL AND r."Ecosystem" = {(int)ecosystem}
                AND r."SourceKind" IS DISTINCT FROM {local}
            GROUP BY r."CanonicalName"
            ORDER BY "Repositories" DESC, r."CanonicalName" COLLATE "C"
            LIMIT {take}
            """).ToArrayAsync(ct);
        return new()
        {
            Coverage = coverage, HasMore = rows.Length > limit,
            Suggestions = [.. rows.Take(limit).Select(x => new PackageSuggestion
            {
                Ecosystem = ecosystem, CanonicalName = x.CanonicalName, DisplayName = x.Name, Repositories = x.Repositories,
                Insertion = $"{PackageNames.Token(ecosystem)}/{x.CanonicalName}"
            })]
        };
    }

    private async Task<CompletePackagesResponse> NamesAsync(DependencyScope scope, DependencyCoverage coverage,
        DependencyEcosystem? ecosystem, string prefix, int limit, CancellationToken ct)
    {
        DependencyEcosystem[] ecosystems = ecosystem is { } e ? [e] : Enum.GetValues<DependencyEcosystem>();
        var exact = ecosystems.Select(x => (Ecosystem: x, Name: PackageEcosystems.CanonicalName((Evidence.DependencyEcosystem)x, prefix))).ToArray();
        int[] exactEcosystems = [.. exact.Select(x => (int)x.Ecosystem)];
        string[] exactNames = [.. exact.Select(x => x.Name)];
        var tenant = scope.TenantId;
        var builds = scope.Builds;
        int? only = (int?)ecosystem;
        string end = prefix + "\U0010FFFF";
        var take = limit + 1;
        // Local rows are repository structure, not packages, as in the usage reads.
        const short local = (short)Evidence.DependencySourceKind.Local;
        var exactRows = await db.Database.SqlQuery<NameRow>($"""
            SELECT lower(k."Name") COLLATE "C" AS "Key", k."Ecosystem", k."Name" AS "CanonicalName", x."Name"
            FROM unnest({exactEcosystems}, {exactNames}) AS k("Ecosystem", "Name")
            CROSS JOIN LATERAL (
                SELECT min(n."Name") AS "Name" FROM (
                    (SELECT p."Name" FROM intelligence.dependency_packages p
                        WHERE (lower(p."CanonicalName") COLLATE "C") = (lower(k."Name") COLLATE "C") AND p."Ecosystem" = k."Ecosystem"
                            AND p."CanonicalName" = k."Name" AND p."TenantId" = {tenant} AND p."BuildId" = ANY({builds})
                            AND p."SourceKind" IS DISTINCT FROM {local} LIMIT 1)
                    UNION ALL
                    (SELECT r."Name" FROM intelligence.dependency_requirements r
                        WHERE (lower(r."CanonicalName") COLLATE "C") = (lower(k."Name") COLLATE "C") AND r."FromPackageOrdinal" IS NULL
                            AND r."Ecosystem" = k."Ecosystem" AND r."CanonicalName" = k."Name" AND r."TenantId" = {tenant} AND r."BuildId" = ANY({builds})
                            AND r."SourceKind" IS DISTINCT FROM {local} LIMIT 1)) n) x
            WHERE x."Name" IS NOT NULL
            """).ToArrayAsync(ct);
        var installed = await db.Database.SqlQuery<NameRow>($"""
            WITH RECURSIVE keys("Key") AS (
                (SELECT lower(p."CanonicalName") COLLATE "C" FROM intelligence.dependency_packages p
                    WHERE p."TenantId" = {tenant} AND (lower(p."CanonicalName") COLLATE "C") >= (lower({prefix}) COLLATE "C")
                        AND (lower(p."CanonicalName") COLLATE "C") < (lower({end}) COLLATE "C")
                    ORDER BY 1 LIMIT 1)
                UNION ALL
                SELECT (SELECT lower(p."CanonicalName") COLLATE "C" FROM intelligence.dependency_packages p
                        WHERE p."TenantId" = {tenant} AND (lower(p."CanonicalName") COLLATE "C") > keys."Key"
                            AND (lower(p."CanonicalName") COLLATE "C") < (lower({end}) COLLATE "C")
                        ORDER BY 1 LIMIT 1)
                FROM keys WHERE keys."Key" IS NOT NULL)
            SELECT keys."Key", x."Ecosystem", x."CanonicalName", x."Name"
            FROM keys CROSS JOIN LATERAL (
                SELECT p."Ecosystem", p."CanonicalName", min(p."Name") AS "Name" FROM intelligence.dependency_packages p
                WHERE p."TenantId" = {tenant} AND (lower(p."CanonicalName") COLLATE "C") = keys."Key" AND p."BuildId" = ANY({builds})
                    AND ({only}::integer IS NULL OR p."Ecosystem" = {only}) AND p."SourceKind" IS DISTINCT FROM {local}
                GROUP BY p."Ecosystem", p."CanonicalName" ORDER BY p."Ecosystem", p."CanonicalName" COLLATE "C") x
            WHERE keys."Key" IS NOT NULL
            LIMIT {take}
            """).ToArrayAsync(ct);
        var declared = await db.Database.SqlQuery<NameRow>($"""
            WITH RECURSIVE keys("Key") AS (
                (SELECT lower(r."CanonicalName") COLLATE "C" FROM intelligence.dependency_requirements r
                    WHERE r."TenantId" = {tenant} AND r."FromPackageOrdinal" IS NULL AND (lower(r."CanonicalName") COLLATE "C") >= (lower({prefix}) COLLATE "C")
                        AND (lower(r."CanonicalName") COLLATE "C") < (lower({end}) COLLATE "C")
                    ORDER BY 1 LIMIT 1)
                UNION ALL
                SELECT (SELECT lower(r."CanonicalName") COLLATE "C" FROM intelligence.dependency_requirements r
                        WHERE r."TenantId" = {tenant} AND r."FromPackageOrdinal" IS NULL AND (lower(r."CanonicalName") COLLATE "C") > keys."Key"
                            AND (lower(r."CanonicalName") COLLATE "C") < (lower({end}) COLLATE "C")
                        ORDER BY 1 LIMIT 1)
                FROM keys WHERE keys."Key" IS NOT NULL)
            SELECT keys."Key", x."Ecosystem", x."CanonicalName", x."Name"
            FROM keys CROSS JOIN LATERAL (
                SELECT r."Ecosystem", r."CanonicalName", min(r."Name") AS "Name" FROM intelligence.dependency_requirements r
                WHERE r."TenantId" = {tenant} AND r."FromPackageOrdinal" IS NULL AND (lower(r."CanonicalName") COLLATE "C") = keys."Key"
                    AND r."BuildId" = ANY({builds}) AND ({only}::integer IS NULL OR r."Ecosystem" = {only})
                    AND r."SourceKind" IS DISTINCT FROM {local}
                GROUP BY r."Ecosystem", r."CanonicalName" ORDER BY r."Ecosystem", r."CanonicalName" COLLATE "C") x
            WHERE keys."Key" IS NOT NULL
            LIMIT {take}
            """).ToArrayAsync(ct);
        // Each scan stops after limit + 1 names in (key, ecosystem, name) order, so the first limit + 1 merged names are
        // complete in both scans.
        var merged = installed.Concat(declared).OrderBy(x => x.Key, StringComparer.Ordinal).ThenBy(x => x.Ecosystem)
            .ThenBy(x => x.CanonicalName, StringComparer.Ordinal).ThenBy(x => x.Name, StringComparer.Ordinal).DistinctBy(x => (x.Ecosystem, x.CanonicalName));
        var suggestions = exactRows.OrderBy(x => x.Ecosystem).Concat(merged).DistinctBy(x => (x.Ecosystem, x.CanonicalName)).Take(take).ToArray();
        return new()
        {
            Coverage = coverage, HasMore = suggestions.Length > limit,
            Suggestions = [.. suggestions.Take(limit).Select(x => new PackageSuggestion
            {
                Ecosystem = (DependencyEcosystem)x.Ecosystem, CanonicalName = x.CanonicalName, DisplayName = x.Name,
                Insertion = $"{PackageNames.Token((DependencyEcosystem)x.Ecosystem)}/{x.CanonicalName}",
                Exact = exactRows.Any(e => e.Ecosystem == x.Ecosystem && e.CanonicalName == x.CanonicalName)
            })]
        };
    }

    private async Task<CompletePackagesResponse> VersionsAsync(DependencyScope scope, DependencyCoverage coverage,
        DependencyEcosystem ecosystem, string name, string prefix, int limit,
        CancellationToken ct)
    {
        var canonical = PackageEcosystems.CanonicalName((Evidence.DependencyEcosystem)ecosystem, name);
        // Versions recorded as tags (Go modules, Composer packages, action refs) carry a v that the typed number may leave out.
        string? tagged = prefix.Length > 0 && char.IsAsciiDigit(prefix[0]) ? "v" + prefix : null;
        var rows = await db.Database.SqlQuery<VersionRow>($"""
            SELECT p."Version", min(p."Name") AS "Name" FROM intelligence.dependency_packages p
            WHERE (lower(p."CanonicalName") COLLATE "C") = (lower({canonical}) COLLATE "C") AND p."Ecosystem" = {(int)ecosystem}
                AND p."CanonicalName" = {canonical} AND p."TenantId" = {scope.TenantId} AND p."BuildId" = ANY({scope.Builds})
                AND (starts_with(p."Version", {prefix}) OR {tagged}::text IS NOT NULL AND starts_with(p."Version", {tagged})) AND p."Version" <> ''
                AND p."SourceKind" IS DISTINCT FROM {(short)Evidence.DependencySourceKind.Local}
            GROUP BY p."Version"
            """).ToArrayAsync(ct);
        var order = VersionOrder.NewestFirst(ecosystem, rows.Select(x => x.Version));
        var token = PackageNames.Token(ecosystem);
        return new()
        {
            Coverage = coverage, HasMore = rows.Length > limit,
            Suggestions = [.. rows.OrderBy(x => order[x.Version]).Take(limit).Select(x => new PackageSuggestion
            {
                Ecosystem = ecosystem, CanonicalName = canonical, DisplayName = x.Name, Version = x.Version, Insertion = $"{token}/{canonical}@{x.Version}"
            })]
        };
    }
}
