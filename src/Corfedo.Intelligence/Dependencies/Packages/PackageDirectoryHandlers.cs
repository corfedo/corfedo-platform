using System.Collections;
using System.Data;
using System.Globalization;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Runtime.Paging;
using Corfedo.Intelligence.Vulnerabilities.Reads;
using Microsoft.EntityFrameworkCore;
using Evidence = Corfedo.Data.Entities.Intelligence;

namespace Corfedo.Intelligence.Dependencies.Packages;

/// <summary>
/// The workspace package directory, read from the directory's rollup. A caller with DependenciesRead and SecurityRead on every
/// active repository reads the rollup in its ranking order. Any other caller is ranked over its own repositories: the packages
/// are walked in the rollup's order in batches, each one's repositories and findings counted over the caller's sets, until no
/// later package can enter the page, because a package's count over a subset never exceeds its count over all repositories.
/// The page's versions then come from the caller's layer-1 rows. Pages continue with a keyset cursor.
/// </summary>
public sealed class ListPackageDirectoryHandler(CorfedoDbContext db, IApplicationAccess access, ICurrentActor actor)
    : IOperationHandler<ListPackageDirectoryRequest, ListPackageDirectoryResponse>
{
    private const string Listing = "package-directory";
    // Packages read per step of the restricted walk.
    private const int Batch = 5000;

    private sealed record PackageRow
    {
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
        public string Name { get; init; } = "";
        public int Repositories { get; init; }
        public int Versions { get; init; }
        public string[] Newest { get; init; } = [];
        public int Open { get; init; }
        public int Uncertain { get; init; }
        public short MaxRank { get; init; }
    }

    private sealed record WalkRow
    {
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
        public short MaxRank { get; init; }
        public int Repositories { get; init; }
        // The repositories of the caller's set that use the package.
        public int Permitted { get; init; }
    }

    private sealed record FindingRow
    {
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
        public long Open { get; init; }
        public long Uncertain { get; init; }
        public short Rank { get; init; }
    }

    private sealed record VersionRow
    {
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
        public int Origin { get; init; }
        public string Text { get; init; } = "";
        public string Name { get; init; } = "";
    }

    /// <summary>The directory's order: highest severity first, then most repositories, then name and ecosystem.</summary>
    private readonly record struct Key : IComparable<Key>
    {
        public required short Rank { get; init; }
        public required long Repositories { get; init; }
        public required string CanonicalName { get; init; }
        public required int Ecosystem { get; init; }

        public int CompareTo(Key other) =>
            Rank != other.Rank ? other.Rank.CompareTo(Rank)
            : Repositories != other.Repositories ? other.Repositories.CompareTo(Repositories)
            : string.CompareOrdinal(CanonicalName, other.CanonicalName) is var name and not 0 ? name
            : Ecosystem.CompareTo(other.Ecosystem);
    }

    /// <summary>A page cursor: the filters it belongs to, the path it was taken on, the total and the last row's key.</summary>
    private sealed record Cursor
    {
        public required bool All { get; init; }
        public required long Total { get; init; }
        public required Key After { get; init; }

        public static string Encode(ListPackageDirectoryRequest request, bool all, long total, Key after) => PageCursor.Encode(Listing,
            request.Ecosystem is { } ecosystem ? PageCursor.Text((int)ecosystem) : "", request.Findings ? "1" : "0", all ? "all" : "own",
            PageCursor.Text(total), PageCursor.Text(after.Rank), PageCursor.Text(after.Repositories), PageCursor.Text(after.Ecosystem),
            after.CanonicalName, request.Query ?? "");

        public static Cursor Decode(ListPackageDirectoryRequest request)
        {
            var fields = PageCursor.Decode(request.Cursor!, Listing, 10);
            var ecosystem = request.Ecosystem is { } value ? PageCursor.Text((int)value) : "";
            if (fields[1] != ecosystem || fields[2] != (request.Findings ? "1" : "0") || fields[3] is not ("all" or "own") || fields[9] != (request.Query ?? "")
                || !short.TryParse(fields[5], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var rank))
                throw new OperationFailure(FailureCode.InvalidArgument, "The cursor does not belong to this listing.");
            return new()
            {
                All = fields[3] == "all", Total = PageCursor.Id(fields[4]),
                After = new() { Rank = rank, Repositories = PageCursor.Id(fields[6]), CanonicalName = fields[8], Ecosystem = checked((int)PageCursor.Id(fields[7])) }
            };
        }
    }

    public ValueTask<ListPackageDirectoryResponse> Handle(ListPackageDirectoryRequest request, CancellationToken cancellationToken) =>
        DependencyDeadline.RunAsync(DependencyDeadline.Read, cancellationToken, async ct =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            var cursor = request.Cursor is null ? null : Cursor.Decode(request);
            var all = await access.CoversAllRepositoriesAsync(RepositoryPermissions.DependenciesRead | RepositoryPermissions.SecurityRead, ct);
            if (cursor is not null && cursor.All != all)
                throw new OperationFailure(FailureCode.Conflict, "Your repository access changed since this cursor was returned. Restart from the first page.");
            return all ? await AllAsync(request, cursor, ct) : await RestrictedAsync(request, cursor, ct);
        });

    private static string? Pattern(string? query) => query is null ? null : "%" + query.Trim().ToLowerInvariant()
        .Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";

    private static Key KeyOf(PackageRow row) => new() { Rank = row.MaxRank, Repositories = row.Repositories, CanonicalName = row.CanonicalName, Ecosystem = row.Ecosystem };

    // Every active repository's dependencies and findings are visible: the rollup is the answer.
    private async Task<ListPackageDirectoryResponse> AllAsync(ListPackageDirectoryRequest request, Cursor? cursor, CancellationToken ct)
    {
        var tenant = actor.TenantId;
        int? ecosystem = (int?)request.Ecosystem;
        var pattern = Pattern(request.Query);
        var findings = request.Findings;
        short? rank = cursor?.After.Rank;
        int? repositories = cursor is null ? null : checked((int)cursor.After.Repositories);
        var name = cursor?.After.CanonicalName;
        int? after = cursor?.After.Ecosystem;
        var rows = await db.Database.SqlQuery<PackageRow>($"""
            SELECT w."Ecosystem", w."CanonicalName", w."Name", w."Repositories", w."Versions", w."Newest", w."Open", w."Uncertain", w."MaxRank"
            FROM intelligence.dependency_workspace_packages w
            WHERE w."TenantId" = {tenant} AND w."Repositories" > 0
                AND ({ecosystem}::integer IS NULL OR w."Ecosystem" = {ecosystem}) AND ({pattern}::text IS NULL OR lower(w."CanonicalName") LIKE {pattern})
                AND (NOT {findings} OR w."MaxRank" >= 0)
                AND ({rank}::smallint IS NULL OR w."MaxRank" < {rank} OR w."MaxRank" = {rank} AND (w."Repositories" < {repositories}
                    OR w."Repositories" = {repositories} AND (w."CanonicalName" > {name} OR w."CanonicalName" = {name} AND w."Ecosystem" > {after})))
            ORDER BY w."MaxRank" DESC, w."Repositories" DESC, w."CanonicalName", w."Ecosystem"
            LIMIT {request.Limit + 1}
            """).ToArrayAsync(ct);
        var total = await db.Database.SqlQuery<long>($"""
            SELECT count(*) AS "Value" FROM intelligence.dependency_workspace_packages w
            WHERE w."TenantId" = {tenant} AND w."Repositories" > 0
                AND ({ecosystem}::integer IS NULL OR w."Ecosystem" = {ecosystem}) AND ({pattern}::text IS NULL OR lower(w."CanonicalName") LIKE {pattern})
                AND (NOT {findings} OR w."MaxRank" >= 0)
            """).SingleAsync(ct);
        var coverage = await DependencyCoverageRead.OfTenantAsync(db, tenant, request.Ecosystem, ct);
        var page = rows.Take(request.Limit).ToArray();
        return new ListPackageDirectoryResponse
        {
            Rows = [.. page.Select(x => new PackageDirectoryRow
            {
                Ecosystem = (DependencyEcosystem)x.Ecosystem, CanonicalName = x.CanonicalName, Name = x.Name, Repositories = x.Repositories,
                Versions = x.Versions, Newest = x.Newest, OpenFindings = x.Open, UncertainFindings = x.Uncertain,
                Severity = x.MaxRank < 0 ? null : SecurityReadModel.FromRank(x.MaxRank)
            })],
            NextCursor = rows.Length > request.Limit ? Cursor.Encode(request, true, total, KeyOf(page[^1])) : null,
            Total = total, Coverage = coverage
        };
    }

    // Some repositories, or some repositories' findings, are hidden: each package is counted over the caller's sets.
    private async Task<ListPackageDirectoryResponse> RestrictedAsync(ListPackageDirectoryRequest request, Cursor? cursor, CancellationToken ct)
    {
        var tenant = actor.TenantId;
        var scope = await DependencyScope.LoadAsync(db, access, tenant, RepositoryPermissions.DependenciesRead, ct);
        var included = scope.Repositories.Values.Where(x => x.Ordinal is not null).ToArray();
        var readable = included.Where(x => x.Permissions.HasFlag(RepositoryPermissions.SecurityRead)).ToArray();
        if (included.Length == 0 || request.Findings && readable.Length == 0)
            return new ListPackageDirectoryResponse { Rows = [], Total = 0, Coverage = await DependencyCoverageRead.OfScopeAsync(db, scope, request.Ecosystem, ct) };
        var length = await db.Database.SqlQuery<int>($"""
            SELECT "SetLength" AS "Value" FROM intelligence.dependency_directories WHERE "TenantId" = {tenant}
            """).SingleAsync(ct);
        var permitted = DirectorySets.Bits(included.Select(x => x.Ordinal!.Value), length);
        var security = DirectorySets.Bits(readable.Select(x => x.Ordinal!.Value), length);
        int? ecosystem = (int?)request.Ecosystem;
        var pattern = Pattern(request.Query);
        var findings = request.Findings;

        var total = cursor?.Total ?? await db.Database.SqlQuery<long>($"""
            SELECT count(*) AS "Value" FROM intelligence.dependency_workspace_packages w
            WHERE w."TenantId" = {tenant} AND w."Repositories" > 0
                AND ({ecosystem}::integer IS NULL OR w."Ecosystem" = {ecosystem}) AND ({pattern}::text IS NULL OR lower(w."CanonicalName") LIKE {pattern})
                AND CASE WHEN w."MemberBits" IS NOT NULL THEN bit_count(w."MemberBits" & {permitted}) > 0
                    ELSE EXISTS (SELECT 1 FROM unnest(w."Members") o WHERE get_bit({permitted}, o) = 1) END
                AND (NOT {findings} OR w."MaxRank" >= 0 AND EXISTS (
                    SELECT 1 FROM intelligence.dependency_directory_findings f
                    JOIN intelligence.dependency_directory_repositories d ON d."TenantId" = f."TenantId" AND d."RepositoryId" = f."RepositoryId"
                    WHERE f."TenantId" = w."TenantId" AND f."Ecosystem" = w."Ecosystem" AND f."CanonicalName" = w."CanonicalName"
                        AND f."Open" + f."Uncertain" > 0 AND get_bit({security}, d."Ordinal") = 1))
            """).SingleAsync(ct);

        // The best Limit + 1 keys after the cursor, ascending; the extra one tells whether a next page exists.
        var need = request.Limit + 1;
        var best = new List<(Key Key, long Open, long Uncertain)>(need + 1);
        Key? last = null;
        while (true)
        {
            short? rank = last?.Rank;
            int? repositories = last is { } l ? checked((int)l.Repositories) : null;
            var name = last?.CanonicalName;
            int? after = last?.Ecosystem;
            var batch = await db.Database.SqlQuery<WalkRow>($"""
                SELECT w."Ecosystem", w."CanonicalName", w."MaxRank", w."Repositories",
                    CASE WHEN w."MemberBits" IS NOT NULL THEN bit_count(w."MemberBits" & {permitted})::integer
                        ELSE (SELECT count(*) FROM unnest(w."Members") o WHERE get_bit({permitted}, o) = 1)::integer END AS "Permitted"
                FROM intelligence.dependency_workspace_packages w
                WHERE w."TenantId" = {tenant} AND w."Repositories" > 0
                    AND ({ecosystem}::integer IS NULL OR w."Ecosystem" = {ecosystem}) AND ({pattern}::text IS NULL OR lower(w."CanonicalName") LIKE {pattern})
                    AND (NOT {findings} OR w."MaxRank" >= 0)
                    AND ({rank}::smallint IS NULL OR w."MaxRank" < {rank} OR w."MaxRank" = {rank} AND (w."Repositories" < {repositories}
                        OR w."Repositories" = {repositories} AND (w."CanonicalName" > {name} OR w."CanonicalName" = {name} AND w."Ecosystem" > {after})))
                ORDER BY w."MaxRank" DESC, w."Repositories" DESC, w."CanonicalName", w."Ecosystem"
                LIMIT {Batch}
                """).ToArrayAsync(ct);
            if (batch.Length == 0) break;
            var used = batch.Where(x => x.Permitted > 0).ToArray();
            var found = await FindingsAsync(tenant, used.Where(x => x.MaxRank >= 0).ToArray(), readable.Length > 0 ? security : null, ct);
            var full = false;
            foreach (var row in batch)
            {
                // A package's own key never ranks above its global key, so no package from here on can enter a full page.
                if (best.Count == need && new Key
                {
                    Rank = row.MaxRank,
                    Repositories = row.Repositories,
                    CanonicalName = row.CanonicalName,
                    Ecosystem = row.Ecosystem,
                }.CompareTo(best[^1].Key) > 0)
                {
                    full = true;
                    break;
                }
                if (row.Permitted == 0) continue;
                var f = found.GetValueOrDefault((row.Ecosystem, row.CanonicalName));
                if (findings && (f is null || f.Open + f.Uncertain == 0)) continue;
                var key = new Key { Rank = f?.Rank ?? -1, Repositories = row.Permitted, CanonicalName = row.CanonicalName, Ecosystem = row.Ecosystem };
                if (cursor is not null && key.CompareTo(cursor.After) <= 0) continue;
                if (best.Count == need && key.CompareTo(best[^1].Key) >= 0) continue;
                var at = best.BinarySearch((key, 0, 0), Comparer<(Key Key, long, long)>.Create((x, y) => x.Key.CompareTo(y.Key)));
                best.Insert(at < 0 ? ~at : at, (key, f?.Open ?? 0, f?.Uncertain ?? 0));
                if (best.Count > need) best.RemoveAt(best.Count - 1);
            }
            if (full || batch.Length < Batch) break;
            last = new Key { Rank = batch[^1].MaxRank, Repositories = batch[^1].Repositories, CanonicalName = batch[^1].CanonicalName, Ecosystem = batch[^1].Ecosystem };
        }

        var page = best.Take(request.Limit).ToArray();
        var versions = await VersionsAsync(tenant, page.Select(x => x.Key).ToArray(), [.. included.Select(x => x.RepositoryId)], ct);
        var secure = readable.Length > 0;
        return new ListPackageDirectoryResponse
        {
            Rows = [.. page.Select(x =>
            {
                var uses = versions[(x.Key.Ecosystem, x.Key.CanonicalName)].ToArray();
                var ecosystemValue = (DependencyEcosystem)x.Key.Ecosystem;
                return new PackageDirectoryRow
                {
                    Ecosystem = ecosystemValue, CanonicalName = x.Key.CanonicalName, Name = uses.Select(u => u.Name).Min(StringComparer.Ordinal) ?? x.Key.CanonicalName,
                    Repositories = x.Key.Repositories, Versions = uses.Length,
                    Newest = PackageDirectoryRollup.Newest(ecosystemValue, uses.Select(u => ((Evidence.PackageOrigin)u.Origin, u.Text))),
                    OpenFindings = secure ? x.Open : null, UncertainFindings = secure ? x.Uncertain : null,
                    Severity = x.Key.Rank < 0 ? null : SecurityReadModel.FromRank(x.Key.Rank)
                };
            })],
            NextCursor = best.Count > request.Limit ? Cursor.Encode(request, false, total, page[^1].Key) : null,
            Total = total, Coverage = await DependencyCoverageRead.OfScopeAsync(db, scope, request.Ecosystem, ct)
        };
    }

    // The findings of the packages over the repositories of the security set; none without one.
    private async Task<Dictionary<(int, string), FindingRow>> FindingsAsync(Guid tenant, WalkRow[] packages, BitArray? security, CancellationToken ct)
    {
        if (security is null || packages.Length == 0) return [];
        int[] ecosystems = [.. packages.Select(x => x.Ecosystem)];
        string[] names = [.. packages.Select(x => x.CanonicalName)];
        return (await db.Database.SqlQuery<FindingRow>($"""
            SELECT f."Ecosystem", f."CanonicalName", sum(f."Open")::bigint AS "Open", sum(f."Uncertain")::bigint AS "Uncertain", max(f."MaxRank") AS "Rank"
            FROM unnest({ecosystems}, {names}) AS k(e, c)
            JOIN intelligence.dependency_directory_findings f ON f."TenantId" = {tenant} AND f."Ecosystem" = k.e AND f."CanonicalName" = k.c
            JOIN intelligence.dependency_directory_repositories d ON d."TenantId" = {tenant} AND d."RepositoryId" = f."RepositoryId"
            WHERE get_bit({security}, d."Ordinal") = 1
            GROUP BY f."Ecosystem", f."CanonicalName"
            """).ToArrayAsync(ct)).ToDictionary(x => (x.Ecosystem, x.CanonicalName));
    }

    // The page packages' use identities over the caller's repositories, from layer 1. The package index is probed first and the
    // repositories filtered afterwards; with the filter in the same scan the planner scans layer 1.
    private async Task<ILookup<(int, string), VersionRow>> VersionsAsync(Guid tenant, Key[] page, long[] repositories, CancellationToken ct)
    {
        if (page.Length == 0) return Array.Empty<VersionRow>().ToLookup(x => (x.Ecosystem, x.CanonicalName));
        int[] ecosystems = [.. page.Select(x => x.Ecosystem)];
        string[] names = [.. page.Select(x => x.CanonicalName)];
        return (await db.Database.SqlQuery<VersionRow>($"""
            WITH uses AS MATERIALIZED (
                SELECT u."Ecosystem", u."CanonicalName", u."Origin", u."Text", u."Name", u."RepositoryId"
                FROM unnest({ecosystems}, {names}) AS k(e, c)
                JOIN intelligence.dependency_directory_uses u ON u."TenantId" = {tenant} AND u."Ecosystem" = k.e AND u."CanonicalName" = k.c)
            SELECT "Ecosystem", "CanonicalName", "Origin", "Text", min("Name") AS "Name" FROM uses
            WHERE "RepositoryId" = ANY({repositories})
            GROUP BY "Ecosystem", "CanonicalName", "Origin", "Text"
            """).ToArrayAsync(ct)).ToLookup(x => (x.Ecosystem, x.CanonicalName));
    }
}

/// <summary>
/// A package's uses grouped by repository. The usage rows are read as for package usage; repositories are ordered by the
/// highest severity of their uses' findings, then by name, and paged. The installed uses of a page get their shortest chain
/// from <see cref="UpwardChains"/>.
/// </summary>
public sealed class ListPackageUsesHandler(CorfedoDbContext db, IApplicationAccess access, ICurrentActor actor)
    : IOperationHandler<ListPackageUsesRequest, ListPackageUsesResponse>
{
    public ValueTask<ListPackageUsesResponse> Handle(ListPackageUsesRequest request, CancellationToken cancellationToken) =>
        DependencyDeadline.RunAsync(DependencyDeadline.Read, cancellationToken, async ct =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            var scope = await DependencyScope.LoadAsync(db, access, actor.TenantId, RepositoryPermissions.DependenciesRead, ct);
            DependencyScope.Check(request.Revision, scope.Revision, "The repositories or their serving builds changed. Restart from the first page.");
            var canonical = PackageEcosystems.CanonicalName((Evidence.DependencyEcosystem)request.Ecosystem, request.Name);
            var rows = (await PackageUsageRows.LoadAsync(db, scope, request.Ecosystem, canonical, request.Origin, request.Text, ct))
                .Where(x => request.Origin is null || x.Origin == request.Origin && x.Text == request.Text).ToArray();
            var findings = await FindingsAsync(scope, request.Ecosystem, canonical, rows.Select(x => x.RepositoryId).Distinct(), ct);
            var overlaps = await RangeOverlaps.OfPackageAsync(db, [.. rows.Where(x => x.Range).Select(x => x.RepositoryId).Distinct()
                .Where(x => scope.Repositories[x].Permissions.HasFlag(RepositoryPermissions.SecurityRead))], (Evidence.DependencyEcosystem)request.Ecosystem, canonical, ct);
            var uses = rows.Select(x =>
            {
                var own = x.Subject is { } subject ? findings[(x.RepositoryId, x.Key.Path, x.Origin, subject)].ToArray() : [];
                return (Row: x, Open: own.LongCount(f => f.Detection == Evidence.VulnerabilityDetection.Affected),
                    Uncertain: own.LongCount(f => f.Detection == Evidence.VulnerabilityDetection.Uncertain), Rank: own.Length == 0 ? (short)-1 : own.Max(f => f.Rank),
                    Overlaps: x.Range ? overlaps.GetValueOrDefault((x.RepositoryId, x.Key.Path, x.Subject!)) : 0);
            }).ToArray();
            var repositories = uses.GroupBy(x => x.Row.RepositoryId).Select(g => (Id: g.Key, Name: g.First().Row.Key.RepositoryName, Rank: g.Max(x => x.Rank), Uses: g.ToArray()))
                .OrderByDescending(x => x.Rank).ThenBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Id).ToArray();
            var pin = ListCursor.Pin(repositories.Select(x => string.Join('\0', x.Id, x.Rank, x.Uses.Length)));
            var start = ListCursor.Position(request.Cursor, DependencyListing.PackageUses, pin, repositories.Length);
            var page = repositories.Skip(start).Take(request.Limit).ToArray();
            var chains = await UpwardChains.FindAsync(db, scope.TenantId, page.SelectMany(x => x.Uses).Where(x => x.Row.Origin == PackageOrigin.Installed)
                .Select(x => (x.Row.Key.BuildId, x.Row.Key.Ordinal)), ct);
            return new ListPackageUsesResponse
            {
                Total = repositories.Length,
                Revision = scope.Revision,
                NextCursor = ListCursor.Next(DependencyListing.PackageUses, pin, start + request.Limit, repositories.Length),
                Repositories = [.. page.Select(x => new PackageUseRepository
                {
                    RepositoryId = x.Id, RepositoryName = x.Name,
                    SecurityReadable = scope.Repositories[x.Id].Permissions.HasFlag(RepositoryPermissions.SecurityRead),
                    Uses = [.. x.Uses.OrderBy(u => u.Row.Key, UsageKey.Comparer).Select(u =>
                    {
                        var chain = u.Row.Origin == PackageOrigin.Installed ? chains.GetValueOrDefault((u.Row.Key.BuildId, u.Row.Key.Ordinal)) : null;
                        return new PackageUse
                        {
                            Path = u.Row.Key.Path, Origin = u.Row.Origin, Text = u.Row.Text, Directness = u.Row.Directness, Kind = u.Row.Kind, Location = u.Row.Key.Location,
                            Via = chain is null ? [] : chain[..^1], Chained = chain is not null, OpenFindings = u.Open, UncertainFindings = u.Uncertain,
                            Severity = u.Rank < 0 ? null : SecurityReadModel.FromRank(u.Rank), DeclaredReason = u.Row.DeclaredReason,
                            PartialOverlaps = u.Overlaps
                        };
                    })]
                })]
            };
        });

    // A finding's subject and evidence file identify the uses it belongs to; the declared origins are declared uses.
    private async Task<ILookup<(long RepositoryId, string Path, PackageOrigin Origin, string Subject), (Evidence.VulnerabilityDetection Detection, short Rank)>> FindingsAsync(
        DependencyScope scope, DependencyEcosystem ecosystem, string canonical, IEnumerable<long> repositories, CancellationToken cancellationToken)
    {
        long[] readable = [.. repositories.Where(x => scope.Repositories[x].Permissions.HasFlag(RepositoryPermissions.SecurityRead))];
        var value = (Evidence.DependencyEcosystem)ecosystem;
        var rows = readable.Length == 0 ? [] : await db.VulnerabilityFindings.AsNoTracking()
            .Where(f => readable.Contains(f.RepositoryId) && f.Ecosystem == value && f.CanonicalName == canonical && f.Detection != Evidence.VulnerabilityDetection.Resolved
                && f.DismissalReason == null)
            .Select(f => new { f.RepositoryId, f.ManifestPath, f.Origin, f.Subject, f.Detection, f.SeverityRank }).ToArrayAsync(cancellationToken);
        return rows.ToLookup(x => (x.RepositoryId, x.ManifestPath, x.Origin switch
        {
            Evidence.VulnerabilityOrigin.Installed => PackageOrigin.Installed,
            Evidence.VulnerabilityOrigin.ActionTag => PackageOrigin.Action,
            _ => PackageOrigin.Declared
        }, x.Subject), x => (x.Detection, x.SeverityRank));
    }
}

/// <summary>
/// The shortest chain from a lockfile's top to each instance, found by walking requirements upward one level at a time
/// for every instance together, through the resolved-ordinal index. A top is a lockfile root (<see cref="LockfileRoots"/>)
/// or an instance nothing requires, such as a workspace member; a local top that is not a root is left out of the chain.
/// Chains list package names from the top to the instance; an instance without a top within 64 levels has none.
/// </summary>
internal static class UpwardChains
{
    private const int Levels = 64;

    private sealed record Node
    {
        public Guid BuildId { get; init; }
        public int PackageOrdinal { get; init; }
        public string Name { get; init; } = "";
        public short Directness { get; init; }
        public short? SourceKind { get; init; }
    }

    private sealed record Parent
    {
        public Guid BuildId { get; init; }
        public int Child { get; init; }
        public int From { get; init; }
    }

    public static async Task<Dictionary<(Guid Build, int Ordinal), string[]>> FindAsync(CorfedoDbContext db, Guid tenantId,
        IEnumerable<(Guid Build, int Ordinal)> instances, CancellationToken cancellationToken)
    {
        var starts = instances.Distinct().ToArray();
        var result = new Dictionary<(Guid, int), string[]>();
        if (starts.Length == 0) return result;
        var nodes = new Dictionary<(Guid, int), Node>();
        async Task ReadAsync(IEnumerable<(Guid Build, int Ordinal)> keys)
        {
            var missing = keys.Where(x => !nodes.ContainsKey(x)).Distinct().ToArray();
            if (missing.Length == 0) return;
            Guid[] builds = [.. missing.Select(x => x.Build)];
            int[] ordinals = [.. missing.Select(x => x.Ordinal)];
            foreach (var node in await db.Database.SqlQuery<Node>($"""
                    SELECT p."BuildId", p."PackageOrdinal", p."Name", p."Directness", p."SourceKind"
                    FROM unnest({builds}, {ordinals}) AS k("BuildId", "Ordinal")
                    JOIN intelligence.dependency_packages p ON p."TenantId" = {tenantId} AND p."BuildId" = k."BuildId" AND p."PackageOrdinal" = k."Ordinal"
                    """).ToArrayAsync(cancellationToken))
                nodes[(node.BuildId, node.PackageOrdinal)] = node;
        }
        bool Top(Node node) => node.Directness == (short)DependencyDirectness.Direct;

        // Each start walks upward breadth first; next holds, per reached instance, the instance below it on the way to the start.
        var walks = starts.ToDictionary(x => x, x => new Dictionary<(Guid, int), (Guid, int)?> { [x] = null });
        var frontiers = starts.ToDictionary(x => x, x => new List<(Guid Build, int Ordinal)> { x });
        await ReadAsync(starts);
        for (var level = 0; level < Levels && frontiers.Count > 0; level++)
        {
            foreach (var (start, frontier) in frontiers.ToArray())
                if (frontier.Where(x => Top(nodes[x])).Select(x => ((Guid, int)?)x).FirstOrDefault() is { } top)
                {
                    result[start] = Chain(walks[start], top);
                    frontiers.Remove(start);
                }
            if (frontiers.Count == 0) break;
            var asked = frontiers.Values.SelectMany(x => x).Distinct().ToArray();
            Guid[] builds = [.. asked.Select(x => x.Build)];
            int[] ordinals = [.. asked.Select(x => x.Ordinal)];
            var parents = (await db.Database.SqlQuery<Parent>($"""
                SELECT r."BuildId", k."Ordinal" AS "Child", r."FromPackageOrdinal" AS "From"
                FROM unnest({builds}, {ordinals}) AS k("BuildId", "Ordinal")
                JOIN intelligence.dependency_requirements r ON r."TenantId" = {tenantId} AND r."BuildId" = k."BuildId" AND r."ResolvedPackageOrdinal" = k."Ordinal"
                WHERE r."FromPackageOrdinal" IS NOT NULL
                ORDER BY r."FromPackageOrdinal"
                """).ToArrayAsync(cancellationToken)).ToLookup(x => (x.BuildId, x.Child), x => (x.BuildId, x.From));
            await ReadAsync(parents.SelectMany(x => x));
            foreach (var (start, frontier) in frontiers.ToArray())
            {
                var walk = walks[start];
                var next = new List<(Guid, int)>();
                foreach (var instance in frontier)
                {
                    if (!parents[instance].Any() && nodes[instance].SourceKind == (short)Evidence.DependencySourceKind.Local && instance != start)
                    {
                        // A local instance nothing requires is a workspace member: the chain starts below it.
                        next.Clear();
                        result[start] = Chain(walk, walk[instance]!.Value);
                        break;
                    }
                    foreach (var parent in parents[instance])
                        if (walk.TryAdd(parent, instance)) next.Add(parent);
                }
                if (result.ContainsKey(start) || next.Count == 0) frontiers.Remove(start);
                else frontiers[start] = next;
            }
        }
        return result;

        string[] Chain(Dictionary<(Guid, int), (Guid, int)?> walk, (Guid, int) top)
        {
            var names = new List<string>();
            for ((Guid, int)? at = top; at is { } key; at = walk[key]) names.Add(nodes[key].Name);
            return [.. names];
        }
    }
}
