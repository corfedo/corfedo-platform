using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Runtime.Scheduling;
using Corfedo.Work;
using Corfedo.Intelligence.Dependencies.Packages;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Corfedo.Intelligence.Vulnerabilities;

public sealed record UpdateSecurityOverview
{
    public required long RepositoryId { get; init; }
}

public sealed record RebuildSecurityOverview;

public sealed record ReconcileSecurityOverview;

/// <summary>
/// Maintenance of the security overview's read model. A repository's rows (<c>security_repository_keys</c>,
/// <c>security_repository_counts</c>) group its open and uncertain, undismissed findings by package version and advisory
/// group, and by severity rank and directness; the workspace rows are their sums, moved by one repository's difference at a
/// time. A run for a repository takes only the tenant's <c>security_workspaces</c> row, so runs of one tenant are serial and
/// every read sees whole repositories; it never locks repositories or findings. A rebuild recomputes the tenant's rows from
/// findings in one transaction under the same row.
/// </summary>
public static class SecurityOverviewReadModel
{
    public static readonly JobDefinition<UpdateSecurityOverview> Definition = JobDefinition.Create<UpdateSecurityOverview>(
        "intelligence.security-overview", policy: new() { Attempts = 5 }, subject: PlatformJobs.RepositorySubject);
    public static readonly JobDefinition<RebuildSecurityOverview> RebuildDefinition = JobDefinition.Create<RebuildSecurityOverview>(
        "intelligence.security-overview-rebuild", policy: new() { Attempts = 5 }, subject: PlatformJobs.TenantSubject);
    public static readonly JobDefinition<ReconcileSecurityOverview> ReconciliationDefinition =
        JobDefinition.Create<ReconcileSecurityOverview>("intelligence.security-overview-reconciliation");

    /// <summary>How often the reconciliation runs, and so how long a repository marked gone may still count on the all-access reads.</summary>
    public static readonly TimeSpan ReconciliationInterval = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The version of the rows' shape and grouping. Increase it with every change of either: the reconciliation then requests
    /// the rebuild of every tenant built with an older version, and the reads report the overview as being prepared until it ends.
    /// </summary>
    public const int Version = 1;

    private const short Affected = (short)VulnerabilityDetection.Affected;
    private const short Uncertain = (short)VulnerabilityDetection.Uncertain;

    // Analysis requests are debounced as the package directory's: 30 seconds after the latest and at most 5 minutes after the
    // first outstanding one.
    internal static async Task RequestAsync(CorfedoDbContext db, JobOperations jobs, Guid tenantId, long repositoryId, CancellationToken cancellationToken) =>
        await jobs.RequestAsync(db.Database.WorkTransaction(), Definition, new() { RepositoryId = repositoryId },
            Schedule.Debounce(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5)), PlatformJobs.ForRepository(tenantId, repositoryId), cancellationToken);

    // Triage shows within seconds; a later debounced request for the repository can move the due run back by its delay.
    internal static async Task RequestNowAsync(CorfedoDbContext db, JobOperations jobs, Guid tenantId, long repositoryId, CancellationToken cancellationToken) =>
        await jobs.RequestAsync(db.Database.WorkTransaction(), Definition, new() { RepositoryId = repositoryId }, Schedule.Now,
            PlatformJobs.ForRepository(tenantId, repositoryId), cancellationToken);

    internal static async Task RequestRebuildAsync(CorfedoDbContext db, JobOperations jobs, Guid tenantId, CancellationToken cancellationToken) =>
        await jobs.RequestForTenantsAsync(db, RebuildDefinition, [tenantId], new(), null, cancellationToken);

    /// <summary>
    /// The repositories whose findings count: active and not gone from their forge. Parameters: <c>@tenant</c> and
    /// <c>@repository</c>, each null for every value.
    /// </summary>
    internal static readonly string CountingSql = $"""
        SELECT r."TenantId", r."RepositoryId" FROM catalog.repositories r
        WHERE r."Lifecycle" = {(int)RepositoryLifecycle.Active} AND r."GoneSince" IS NULL
            AND (@tenant::uuid IS NULL OR r."TenantId" = @tenant) AND (@repository::bigint IS NULL OR r."RepositoryId" = @repository)
        """;

    // Unresolved, undismissed findings, the only ones the read model counts.
    private static readonly string UnresolvedSql = $"""f."Detection" IN ({Affected}, {Uncertain}) AND f."DismissalReason" IS NULL""";

    // A concrete finding has an installed or declared version, as UpgradeCandidates.Concrete. Declared before the
    // fields built from it, which static initialization reads in order.
    private static readonly string ConcreteSql = $"""f."Origin" IN ({(short)VulnerabilityOrigin.Installed}, {(short)VulnerabilityOrigin.Declared})""";

    // Counts of a group of findings: open and uncertain, open per severity rank, concrete open per rank, concrete and installed open.
    private static readonly string CountColumnsSql = $"""
        count(*) FILTER (WHERE f."Detection" = {Affected})::integer AS "Open", count(*) FILTER (WHERE f."Detection" = {Uncertain})::integer AS "Uncertain",
        ARRAY[{string.Join(", ", Enumerable.Range(0, 6).Select(i => $"count(*) FILTER (WHERE f.\"Detection\" = {Affected} AND f.\"SeverityRank\" = {i})"))}]::integer[] AS "OpenRanks",
        ARRAY[{string.Join(", ", Enumerable.Range(0, 6).Select(i => $"count(*) FILTER (WHERE f.\"Detection\" = {Affected} AND {ConcreteSql} AND f.\"SeverityRank\" = {i})"))}]::integer[]
            AS "ConcreteRanks",
        count(*) FILTER (WHERE f."Detection" = {Affected} AND {ConcreteSql})::integer AS "Concrete",
        count(*) FILTER (WHERE f."Detection" = {Affected} AND f."Origin" = {(short)VulnerabilityOrigin.Installed})::integer AS "Installed"
        """;

    // The smallest package name of the open findings, or of the uncertain ones without open findings.
    private static readonly string PackageNameSql = $"""
        coalesce(min(f."PackageName" COLLATE "C") FILTER (WHERE f."Detection" = {Affected}), min(f."PackageName" COLLATE "C")) AS "PackageName"
        """;

    private static readonly string DirectnessSql = $"""
        CASE WHEN f."IsDirect" THEN {(short)DependencyDirectness.Direct} WHEN NOT f."IsDirect" THEN {(short)DependencyDirectness.Transitive}
            ELSE {(short)DependencyDirectness.Unknown} END::smallint
        """;

    /// <summary>The highest severity rank whose count is positive, -1 without; <paramref name="rank"/> gives the SQL count of a rank 0–5.</summary>
    internal static string MaxRankSql(Func<int, string> rank) =>
        $"CASE {string.Join(" ", Enumerable.Range(0, 6).Reverse().Select(i => $"WHEN {rank(i)} > 0 THEN {i}"))} ELSE -1 END::smallint";

    /// <summary>The highest severity rank of a rank-count array column (1-based in SQL) with a count, -1 without.</summary>
    internal static string MaxRankSql(string array) => MaxRankSql(i => $"{array}[{i + 1}]");

    // A repository's findings grouped by key and by severity rank and directness in one statement, so both come from one snapshot.
    private static readonly string GroupSql = $"""
        SELECT GROUPING(f."GroupId") = 0 AS "Key", f."Ecosystem", f."CanonicalName" COLLATE "C" AS "CanonicalName", f."Subject" COLLATE "C" AS "Subject",
            f."GroupId", {PackageNameSql}, f."SeverityRank", {DirectnessSql} AS "Directness", {CountColumnsSql}
        FROM intelligence.vulnerability_findings f
        WHERE f."TenantId" = @tenant AND f."RepositoryId" = @repository AND {UnresolvedSql}
        GROUP BY GROUPING SETS ((f."Ecosystem", f."CanonicalName", f."Subject", f."GroupId"), (f."SeverityRank", f."IsDirect"))
        """;

    private sealed record FindingGroup
    {
        public bool Key { get; init; }
        public int? Ecosystem { get; init; }
        public string? CanonicalName { get; init; }
        public string? Subject { get; init; }
        public long? GroupId { get; init; }
        public string? PackageName { get; init; }
        public short? SeverityRank { get; init; }
        public short Directness { get; init; }
        public int Open { get; init; }
        public int Uncertain { get; init; }
        public int[] OpenRanks { get; init; } = [];
        public int[] ConcreteRanks { get; init; } = [];
        public int Concrete { get; init; }
        public int Installed { get; init; }
    }

    private readonly record struct KeyOf
    {
        public required int Ecosystem { get; init; }
        public required string CanonicalName { get; init; }
        public required string Subject { get; init; }
        public required long GroupId { get; init; }
    }

    // A key's counts in one repository; the same columns as security_repository_keys.
    private sealed record KeyCounts
    {
        public static readonly KeyCounts None = new();

        public string PackageName { get; init; } = "";
        public int Open { get; init; }
        public int Uncertain { get; init; }
        public int[] OpenRanks { get; init; } = new int[6];
        public int[] ConcreteRanks { get; init; } = new int[6];
        public int Concrete { get; init; }
        public int Installed { get; init; }

        public bool SameAs(KeyCounts other) => PackageName == other.PackageName && Open == other.Open && Uncertain == other.Uncertain
            && OpenRanks.SequenceEqual(other.OpenRanks) && ConcreteRanks.SequenceEqual(other.ConcreteRanks) && Concrete == other.Concrete
            && Installed == other.Installed;
    }

    // The difference of one key's counts, with the repository entering (1) or leaving (-1) the key's repositories with open findings.
    private sealed record KeyDelta
    {
        public required KeyOf Key { get; init; }
        public required int Repositories { get; init; }
        public required int Open { get; init; }
        public required int Uncertain { get; init; }
        public required int[] OpenRanks { get; init; }
        public required int[] ConcreteRanks { get; init; }
        public required int Concrete { get; init; }
        public required int Installed { get; init; }
    }

    private sealed record WorkspaceState
    {
        public int Version { get; init; }
    }

    /// <summary>
    /// Brings a repository's rows to its current findings in one transaction under the workspace row and the job fence; a
    /// tenant without a workspace row or with another version is left unchanged. Returns whether any row changed. The run waits
    /// at most 5 s for the workspace row, which other runs hold for well under a second and a rebuild for longer, and then fails
    /// with <see cref="PostgresErrorCodes.LockNotAvailable"/>.
    /// </summary>
    internal static async Task<bool> UpdateAsync(CorfedoDbContext db, JobRun job, Guid tenantId, long repositoryId, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var workspace = await LockWorkspaceAsync(db, tenantId, bounded: true, cancellationToken);
        var changed = false;
        if (workspace?.Version == Version)
        {
            var counts = await db.Database.SqlQueryRaw<CountingRepository>(CountingSql, Parameters(tenantId, repositoryId)).AnyAsync(cancellationToken);
            changed = await ApplyAsync(db, tenantId, repositoryId, counts, cancellationToken);
        }
        await job.GuardAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return changed;
    }

    /// <summary>
    /// Subtracts a removed repository's rows and deletes them, inside the caller's transaction, which holds the repository lock
    /// and comes before the deletion of the repository's findings. Under another version the rows stay: a newer release's
    /// reconciliation finds the stamp of a repository that no longer counts and its run subtracts them, and an older version is
    /// rebuilt.
    /// </summary>
    internal static async Task RemoveAsync(CorfedoDbContext db, Guid tenantId, long repositoryId, CancellationToken cancellationToken)
    {
        var workspace = await LockWorkspaceAsync(db, tenantId, bounded: false, cancellationToken);
        if (workspace?.Version == Version) await ApplyAsync(db, tenantId, repositoryId, false, cancellationToken);
    }

    private sealed record CountingRepository
    {
        public Guid TenantId { get; init; }
        public long RepositoryId { get; init; }
    }

    // Locks the tenant's workspace row, waiting at most 5 s when bounded and as long as its holder otherwise; null without one.
    private static async Task<WorkspaceState?> LockWorkspaceAsync(CorfedoDbContext db, Guid tenantId, bool bounded, CancellationToken cancellationToken)
    {
        if (bounded) await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '5s'", cancellationToken);
        var workspace = await db.Database.SqlQuery<WorkspaceState>($"""
            SELECT "Version" FROM intelligence.security_workspaces WHERE "TenantId" = {tenantId} FOR UPDATE
            """).SingleOrDefaultAsync(cancellationToken);
        if (bounded) await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = DEFAULT", cancellationToken);
        return workspace;
    }

    /// <summary>
    /// Moves the repository's rows and the workspace rows to its findings, or to none when it no longer counts. The newest
    /// change of its findings is read before them, so the stamp never claims a change the rows lack. Returns whether any row changed.
    /// </summary>
    private static async Task<bool> ApplyAsync(CorfedoDbContext db, Guid tenantId, long repositoryId, bool counts, CancellationToken cancellationToken)
    {
        var latest = await db.VulnerabilityFindings.Where(x => x.TenantId == tenantId && x.RepositoryId == repositoryId)
            .MaxAsync(x => (DateTimeOffset?)x.ChangedAt, cancellationToken);
        var groups = !counts ? [] : await db.Database.SqlQueryRaw<FindingGroup>(GroupSql,
            new NpgsqlParameter<Guid>("tenant", tenantId), new NpgsqlParameter<long>("repository", repositoryId)).ToArrayAsync(cancellationToken);
        var stamp = await db.SecurityRepositories.AsNoTracking().Where(x => x.TenantId == tenantId && x.RepositoryId == repositoryId)
            .Select(x => new { x.FindingsChangedAt }).SingleOrDefaultAsync(cancellationToken);
        if (stamp is null && !counts) return false;
        var storedKeys = await db.SecurityRepositoryKeys.AsNoTracking().Where(x => x.TenantId == tenantId && x.RepositoryId == repositoryId)
            .ToArrayAsync(cancellationToken);
        var storedCounts = await db.SecurityRepositoryCounts.AsNoTracking().Where(x => x.TenantId == tenantId && x.RepositoryId == repositoryId)
            .ToArrayAsync(cancellationToken);

        var before = storedKeys.ToDictionary(x => new KeyOf { Ecosystem = (int)x.Ecosystem, CanonicalName = x.CanonicalName, Subject = x.Subject, GroupId = x.GroupId },
            x => new KeyCounts
            {
                PackageName = x.PackageName, Open = x.Open, Uncertain = x.Uncertain, OpenRanks = x.OpenRanks, ConcreteRanks = x.ConcreteRanks, Concrete = x.Concrete,
                Installed = x.Installed
            });
        var after = groups.Where(x => x.Key).ToDictionary(
            x => new KeyOf { Ecosystem = x.Ecosystem!.Value, CanonicalName = x.CanonicalName!, Subject = x.Subject!, GroupId = x.GroupId!.Value },
            x => new KeyCounts
            {
                PackageName = x.PackageName!, Open = x.Open, Uncertain = x.Uncertain, OpenRanks = x.OpenRanks, ConcreteRanks = x.ConcreteRanks, Concrete = x.Concrete,
                Installed = x.Installed
            });
        KeyOf[] changedKeys = [.. before.Keys.Union(after.Keys).Where(k => !before.GetValueOrDefault(k, KeyCounts.None).SameAs(after.GetValueOrDefault(k, KeyCounts.None)))];
        var deltas = changedKeys.Select(k =>
        {
            var o = before.GetValueOrDefault(k, KeyCounts.None);
            var n = after.GetValueOrDefault(k, KeyCounts.None);
            return new KeyDelta
            {
                Key = k, Repositories = (n.Open > 0 ? 1 : 0) - (o.Open > 0 ? 1 : 0), Open = n.Open - o.Open, Uncertain = n.Uncertain - o.Uncertain,
                OpenRanks = [.. n.OpenRanks.Zip(o.OpenRanks, (a, b) => a - b)], ConcreteRanks = [.. n.ConcreteRanks.Zip(o.ConcreteRanks, (a, b) => a - b)],
                Concrete = n.Concrete - o.Concrete, Installed = n.Installed - o.Installed
            };
        }).Where(x => x.Open != 0 || x.Uncertain != 0 || x.Repositories != 0 || x.OpenRanks.Any(r => r != 0) || x.ConcreteRanks.Any(r => r != 0)
            || x.Concrete != 0 || x.Installed != 0).ToArray();

        var countsBefore = storedCounts.Select(x => (x.SeverityRank, (short)x.Directness, x.Open, x.Uncertain)).Order().ToArray();
        var countsAfter = groups.Where(x => !x.Key).Select(x => (x.SeverityRank!.Value, x.Directness, x.Open, x.Uncertain)).Order().ToArray();
        var countsChanged = !countsBefore.SequenceEqual(countsAfter);

        if (stamp is null)
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO intelligence.security_repositories ("TenantId", "RepositoryId", "FindingsChangedAt") VALUES ({tenantId}, {repositoryId}, {latest})
                """, cancellationToken);
        if (deltas.Length > 0) await MoveWorkspaceAsync(db, tenantId, deltas, cancellationToken);
        if (!counts)
        {
            // Its key and count rows cascade.
            await db.SecurityRepositories.Where(x => x.TenantId == tenantId && x.RepositoryId == repositoryId).ExecuteDeleteAsync(cancellationToken);
            return true;
        }
        if (changedKeys.Length > 0) await ReplaceKeysAsync(db, tenantId, repositoryId, changedKeys, after, cancellationToken);
        if (countsChanged)
        {
            await db.SecurityRepositoryCounts.Where(x => x.TenantId == tenantId && x.RepositoryId == repositoryId).ExecuteDeleteAsync(cancellationToken);
            if (countsAfter.Length > 0)
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO intelligence.security_repository_counts ("TenantId", "RepositoryId", "SeverityRank", "Directness", "Open", "Uncertain")
                    SELECT {tenantId}, {repositoryId}, k.* FROM unnest({countsAfter.Select(x => x.Item1).ToArray()}, {countsAfter.Select(x => x.Item2).ToArray()},
                        {countsAfter.Select(x => x.Open).ToArray()}, {countsAfter.Select(x => x.Uncertain).ToArray()}) AS k
                    """, cancellationToken);
        }
        if (stamp is not null && stamp.FindingsChangedAt != latest)
            await db.SecurityRepositories.Where(x => x.TenantId == tenantId && x.RepositoryId == repositoryId)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.FindingsChangedAt, latest), cancellationToken);
        return stamp is null || changedKeys.Length > 0 || countsChanged;
    }

    /// <summary>
    /// Adds the differences to the workspace keys: keys left without open or uncertain findings are deleted, existing keys move,
    /// and keys no other repository has get a row. Then the package versions of the changed keys are recomputed from the keys.
    /// </summary>
    private static async Task MoveWorkspaceAsync(CorfedoDbContext db, Guid tenantId, KeyDelta[] deltas, CancellationToken cancellationToken)
    {
        NpgsqlParameter[] Arrays(KeyDelta[] rows) =>
        [
            new NpgsqlParameter<Guid>("tenant", tenantId), new NpgsqlParameter<int[]>("e", [.. rows.Select(x => x.Key.Ecosystem)]),
            new NpgsqlParameter<string[]>("c", [.. rows.Select(x => x.Key.CanonicalName)]), new NpgsqlParameter<string[]>("s", [.. rows.Select(x => x.Key.Subject)]),
            new NpgsqlParameter<long[]>("g", [.. rows.Select(x => x.Key.GroupId)]), new NpgsqlParameter<int[]>("rp", [.. rows.Select(x => x.Repositories)]),
            new NpgsqlParameter<int[]>("o", [.. rows.Select(x => x.Open)]), new NpgsqlParameter<int[]>("u", [.. rows.Select(x => x.Uncertain)]),
            new NpgsqlParameter<int[]>("cc", [.. rows.Select(x => x.Concrete)]), new NpgsqlParameter<int[]>("i", [.. rows.Select(x => x.Installed)]),
            .. Enumerable.Range(0, 6).Select(r => new NpgsqlParameter<int[]>($"r{r}", [.. rows.Select(x => x.OpenRanks[r])])),
            .. Enumerable.Range(0, 6).Select(r => new NpgsqlParameter<int[]>($"c{r}", [.. rows.Select(x => x.ConcreteRanks[r])]))
        ];

        // Layer 2 is the sum of layer 1, so a key whose open and uncertain counts reach zero has no findings left.
        await db.Database.ExecuteSqlRawAsync(DeleteEmptyKeysSql, Arrays(deltas), cancellationToken);
        var moved = await db.Database.SqlQueryRaw<WorkspaceKeyRow>(MoveKeysSql, Arrays(deltas)).ToArrayAsync(cancellationToken);
        var existing = moved.Select(x => new KeyOf { Ecosystem = x.Ecosystem, CanonicalName = x.CanonicalName, Subject = x.Subject, GroupId = x.GroupId }).ToHashSet();
        // A key without a workspace row has no other repository's findings, so its difference is this repository's rows; a key
        // deleted above has none left.
        KeyDelta[] added = [.. deltas.Where(x => !existing.Contains(x.Key) && x.Open + x.Uncertain > 0)];
        if (added.Length > 0)
            await db.Database.ExecuteSqlRawAsync(AddKeysSql, Arrays(added), cancellationToken);

        // The package versions of the changed keys, recomputed from their concrete keys; a version without one has no row.
        var versions = deltas.Select(x => (x.Key.Ecosystem, x.Key.CanonicalName, x.Key.Subject)).Distinct().ToArray();
        int[] ecosystems = [.. versions.Select(x => x.Ecosystem)];
        string[] names = [.. versions.Select(x => x.CanonicalName)];
        string[] subjects = [.. versions.Select(x => x.Subject)];
        await db.Database.ExecuteSqlRawAsync(RecomputeVersionsSql, VersionArrays(), cancellationToken);
        await db.Database.ExecuteSqlRawAsync("""
            DELETE FROM intelligence.security_workspace_versions x USING unnest(@e, @c, @s) AS v(e, c, s)
            WHERE x."TenantId" = @tenant AND x."Ecosystem" = v.e AND x."CanonicalName" = v.c AND x."Subject" = v.s
                AND NOT EXISTS (SELECT 1 FROM intelligence.security_workspace_keys w WHERE w."TenantId" = x."TenantId" AND w."Ecosystem" = x."Ecosystem"
                    AND w."CanonicalName" = x."CanonicalName" AND w."Subject" = x."Subject" AND w."Concrete" > 0)
            """, VersionArrays(), cancellationToken);

        NpgsqlParameter[] VersionArrays() =>
        [
            new NpgsqlParameter<Guid>("tenant", tenantId), new NpgsqlParameter<int[]>("e", ecosystems), new NpgsqlParameter<string[]>("c", names),
            new NpgsqlParameter<string[]>("s", subjects)
        ];
    }

    private static readonly string MoveKeysSql = $"""
        UPDATE intelligence.security_workspace_keys w SET "Repositories" = w."Repositories" + k.rp, "Open" = w."Open" + k.o,
            "Uncertain" = w."Uncertain" + k.u, "Concrete" = w."Concrete" + k.cc, "Installed" = w."Installed" + k.i,
            "OpenRanks" = ARRAY[{string.Join(", ", Enumerable.Range(0, 6).Select(r => $"w.\"OpenRanks\"[{r + 1}] + k.r{r}"))}],
            "ConcreteRanks" = ARRAY[{string.Join(", ", Enumerable.Range(0, 6).Select(r => $"w.\"ConcreteRanks\"[{r + 1}] + k.c{r}"))}],
            "MaxRank" = {MaxRankSql(r => $"w.\"OpenRanks\"[{r + 1}] + k.r{r}")}
        FROM {DeltasSql}
        WHERE {KeyMatchSql}
        RETURNING w."Ecosystem", w."CanonicalName", w."Subject", w."GroupId"
        """;

    private static readonly string DeleteEmptyKeysSql = $"""
        DELETE FROM intelligence.security_workspace_keys w USING {DeltasSql}
        WHERE {KeyMatchSql} AND w."Open" + k.o = 0 AND w."Uncertain" + k.u = 0
        """;

    private static readonly string AddKeysSql = $"""
        INSERT INTO intelligence.security_workspace_keys ("TenantId", "Ecosystem", "CanonicalName", "Subject", "GroupId", "Repositories", "Open",
            "Uncertain", "OpenRanks", "ConcreteRanks", "Concrete", "Installed", "MaxRank")
        SELECT @tenant, k.e, k.c, k.s, k.g, k.rp, k.o, k.u, ARRAY[k.r0, k.r1, k.r2, k.r3, k.r4, k.r5], ARRAY[k.c0, k.c1, k.c2, k.c3, k.c4, k.c5],
            k.cc, k.i, {MaxRankSql(r => $"k.r{r}")}
        FROM {DeltasSql}
        """;

    private static readonly string RecomputeVersionsSql = $"""
        INSERT INTO intelligence.security_workspace_versions ("TenantId", "Ecosystem", "CanonicalName", "Subject", "ConcreteRanks", "ConcreteOpen",
            "ConcreteMaxRank", "Installed")
        SELECT a."TenantId", a."Ecosystem", a."CanonicalName", a."Subject", a.r, a.o, {MaxRankSql("a.r")}, a.i
        FROM (SELECT x."TenantId", x."Ecosystem", x."CanonicalName", x."Subject", {SumRanksSql("ConcreteRanks")} AS r, sum(x."Concrete")::integer AS o,
                sum(x."Installed")::integer AS i
            FROM unnest(@e, @c, @s) AS v(e, c, s)
            JOIN intelligence.security_workspace_keys x ON x."TenantId" = @tenant AND x."Ecosystem" = v.e AND x."CanonicalName" = v.c AND x."Subject" = v.s
                AND x."Concrete" > 0
            GROUP BY x."TenantId", x."Ecosystem", x."CanonicalName", x."Subject") a
        ON CONFLICT ("TenantId", "Ecosystem", "CanonicalName", "Subject") DO UPDATE SET "ConcreteRanks" = excluded."ConcreteRanks",
            "ConcreteOpen" = excluded."ConcreteOpen", "ConcreteMaxRank" = excluded."ConcreteMaxRank", "Installed" = excluded."Installed"
        """;

    private static readonly string RebuildRepositoriesSql = $"""
        INSERT INTO intelligence.security_repositories ("TenantId", "RepositoryId", "FindingsChangedAt")
        SELECT r."TenantId", r."RepositoryId", (SELECT max(f."ChangedAt") FROM intelligence.vulnerability_findings f
            WHERE f."TenantId" = r."TenantId" AND f."RepositoryId" = r."RepositoryId")
        FROM ({CountingSql}) r
        """;

    private static readonly string RebuildRepositoryKeysSql = $"""
        INSERT INTO intelligence.security_repository_keys ("TenantId", "RepositoryId", "Ecosystem", "CanonicalName", "Subject", "GroupId", "PackageName", "Open",
            "Uncertain", "OpenRanks", "ConcreteRanks", "Concrete", "Installed", "MaxRank", "ConcreteMaxRank")
        SELECT g.*, {MaxRankSql("g.\"OpenRanks\"")}, {MaxRankSql("g.\"ConcreteRanks\"")}
        FROM (SELECT f."TenantId", f."RepositoryId", f."Ecosystem", f."CanonicalName" COLLATE "C" AS "CanonicalName",
                f."Subject" COLLATE "C" AS "Subject", f."GroupId", {PackageNameSql}, {CountColumnsSql}
            FROM intelligence.vulnerability_findings f
            JOIN intelligence.security_repositories s ON s."TenantId" = f."TenantId" AND s."RepositoryId" = f."RepositoryId"
            WHERE f."TenantId" = @tenant AND {UnresolvedSql}
            GROUP BY f."TenantId", f."RepositoryId", f."Ecosystem", f."CanonicalName", f."Subject", f."GroupId") g
        """;

    private static readonly string RebuildRepositoryCountsSql = $"""
        INSERT INTO intelligence.security_repository_counts ("TenantId", "RepositoryId", "SeverityRank", "Directness", "Open", "Uncertain")
        SELECT f."TenantId", f."RepositoryId", f."SeverityRank", {DirectnessSql}, count(*) FILTER (WHERE f."Detection" = {Affected})::integer,
            count(*) FILTER (WHERE f."Detection" = {Uncertain})::integer
        FROM intelligence.vulnerability_findings f
        JOIN intelligence.security_repositories s ON s."TenantId" = f."TenantId" AND s."RepositoryId" = f."RepositoryId"
        WHERE f."TenantId" = @tenant AND {UnresolvedSql}
        GROUP BY f."TenantId", f."RepositoryId", f."SeverityRank", f."IsDirect"
        """;

    private static readonly string RebuildWorkspaceKeysSql = $"""
        INSERT INTO intelligence.security_workspace_keys ("TenantId", "Ecosystem", "CanonicalName", "Subject", "GroupId", "Repositories", "Open", "Uncertain",
            "OpenRanks", "ConcreteRanks", "Concrete", "Installed", "MaxRank")
        SELECT g.*, {MaxRankSql("g.\"OpenRanks\"")}
        FROM (SELECT x."TenantId", x."Ecosystem", x."CanonicalName", x."Subject", x."GroupId", count(*) FILTER (WHERE x."Open" > 0)::integer,
                sum(x."Open")::integer, sum(x."Uncertain")::integer, {SumRanksSql("OpenRanks")} AS "OpenRanks", {SumRanksSql("ConcreteRanks")},
                sum(x."Concrete")::integer, sum(x."Installed")::integer
            FROM intelligence.security_repository_keys x WHERE x."TenantId" = @tenant
            GROUP BY x."TenantId", x."Ecosystem", x."CanonicalName", x."Subject", x."GroupId") g
        """;

    private static readonly string RebuildWorkspaceVersionsSql = $"""
        INSERT INTO intelligence.security_workspace_versions ("TenantId", "Ecosystem", "CanonicalName", "Subject", "ConcreteRanks", "ConcreteOpen",
            "ConcreteMaxRank", "Installed")
        SELECT g."TenantId", g."Ecosystem", g."CanonicalName", g."Subject", g.r, g.o, {MaxRankSql("g.r")}, g.i
        FROM (SELECT x."TenantId", x."Ecosystem", x."CanonicalName", x."Subject", {SumRanksSql("ConcreteRanks")} AS r, sum(x."Concrete")::integer AS o,
                sum(x."Installed")::integer AS i
            FROM intelligence.security_workspace_keys x WHERE x."TenantId" = @tenant AND x."Concrete" > 0
            GROUP BY x."TenantId", x."Ecosystem", x."CanonicalName", x."Subject") g
        """;

    private sealed record WorkspaceKeyRow
    {
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
        public string Subject { get; init; } = "";
        public long GroupId { get; init; }
    }

    private const string DeltasSql = """
        unnest(@e, @c, @s, @g, @rp, @o, @u, @cc, @i, @r0, @r1, @r2, @r3, @r4, @r5, @c0, @c1, @c2, @c3, @c4, @c5)
            AS k(e, c, s, g, rp, o, u, cc, i, r0, r1, r2, r3, r4, r5, c0, c1, c2, c3, c4, c5)
        """;

    private const string KeyMatchSql = """
        w."TenantId" = @tenant AND w."Ecosystem" = k.e AND w."CanonicalName" = k.c AND w."Subject" = k.s AND w."GroupId" = k.g
        """;

    // Replaces the repository's rows of the changed keys with their current counts.
    private static async Task ReplaceKeysAsync(CorfedoDbContext db, Guid tenantId, long repositoryId, KeyOf[] changed,
        Dictionary<KeyOf, KeyCounts> after, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlAsync($"""
            DELETE FROM intelligence.security_repository_keys x
            USING unnest({changed.Select(x => x.Ecosystem).ToArray()}, {changed.Select(x => x.CanonicalName).ToArray()}, {changed.Select(x => x.Subject).ToArray()},
                {changed.Select(x => x.GroupId).ToArray()}) AS k(e, c, s, g)
            WHERE x."TenantId" = {tenantId} AND x."RepositoryId" = {repositoryId} AND x."Ecosystem" = k.e AND x."CanonicalName" = k.c AND x."Subject" = k.s
                AND x."GroupId" = k.g
            """, cancellationToken);
        var rows = changed.Where(after.ContainsKey).Select(k => (Key: k, Counts: after[k])).ToArray();
        if (rows.Length == 0) return;
        int[] Open(int r) => [.. rows.Select(x => x.Counts.OpenRanks[r])];
        int[] Concrete(int r) => [.. rows.Select(x => x.Counts.ConcreteRanks[r])];
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO intelligence.security_repository_keys ("TenantId", "RepositoryId", "Ecosystem", "CanonicalName", "Subject", "GroupId", "PackageName", "Open",
                "Uncertain", "OpenRanks", "ConcreteRanks", "Concrete", "Installed", "MaxRank", "ConcreteMaxRank")
            SELECT {tenantId}, {repositoryId}, k.e, k.c, k.s, k.g, k.p, k.o, k.u, ARRAY[k.r0, k.r1, k.r2, k.r3, k.r4, k.r5], ARRAY[k.c0, k.c1, k.c2, k.c3, k.c4, k.c5],
                k.cc, k.i, k.m, k.cm
            FROM unnest({rows.Select(x => x.Key.Ecosystem).ToArray()}, {rows.Select(x => x.Key.CanonicalName).ToArray()}, {rows.Select(x => x.Key.Subject).ToArray()},
                {rows.Select(x => x.Key.GroupId).ToArray()}, {rows.Select(x => x.Counts.PackageName).ToArray()}, {rows.Select(x => x.Counts.Open).ToArray()},
                {rows.Select(x => x.Counts.Uncertain).ToArray()}, {Open(0)}, {Open(1)}, {Open(2)}, {Open(3)}, {Open(4)}, {Open(5)},
                {Concrete(0)}, {Concrete(1)}, {Concrete(2)}, {Concrete(3)}, {Concrete(4)}, {Concrete(5)}, {rows.Select(x => x.Counts.Concrete).ToArray()},
                {rows.Select(x => x.Counts.Installed).ToArray()}, {rows.Select(x => MaxRank(x.Counts.OpenRanks)).ToArray()},
                {rows.Select(x => MaxRank(x.Counts.ConcreteRanks)).ToArray()})
                AS k(e, c, s, g, p, o, u, r0, r1, r2, r3, r4, r5, c0, c1, c2, c3, c4, c5, cc, i, m, cm)
            """, cancellationToken);
    }

    private static short MaxRank(int[] ranks) => (short)Array.FindLastIndex(ranks, x => x > 0);

    /// <summary>
    /// Recomputes the tenant's rows from findings in one transaction under the workspace row and sets this release's version:
    /// every counting repository stamped first, its keys and counts grouped from findings, the workspace keys from the
    /// repositories' keys and the versions from the workspace keys. Waits at most 5 s for the workspace row. Returns whether it
    /// rebuilt; a workspace a newer release built is left to it.
    /// </summary>
    internal static async Task<bool> RebuildAsync(CorfedoDbContext db, JobRun job, Guid tenantId, CancellationToken cancellationToken)
    {
        // A new workspace row is committed first with version 0, so runs during the rebuild wait for it rather than finding no row.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO intelligence.security_workspaces ("TenantId", "Version") VALUES ({tenantId}, 0) ON CONFLICT DO NOTHING
            """, cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var workspace = await LockWorkspaceAsync(db, tenantId, bounded: true, cancellationToken);
        if (workspace is null || workspace.Version > Version) return false;
        var tenant = new NpgsqlParameter<Guid>("tenant", tenantId);
        await db.SecurityRepositories.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(cancellationToken);
        await db.SecurityWorkspaceKeys.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(cancellationToken);
        await db.SecurityWorkspaceVersions.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync(RebuildRepositoriesSql, [tenant, new NpgsqlParameter("repository", NpgsqlDbType.Bigint) { Value = DBNull.Value }], cancellationToken);
        await db.Database.ExecuteSqlRawAsync(RebuildRepositoryKeysSql, [new NpgsqlParameter<Guid>("tenant", tenantId)], cancellationToken);
        await db.Database.ExecuteSqlRawAsync(RebuildRepositoryCountsSql, [new NpgsqlParameter<Guid>("tenant", tenantId)], cancellationToken);
        await db.Database.ExecuteSqlRawAsync(RebuildWorkspaceKeysSql, [new NpgsqlParameter<Guid>("tenant", tenantId)], cancellationToken);
        await db.Database.ExecuteSqlRawAsync(RebuildWorkspaceVersionsSql, [new NpgsqlParameter<Guid>("tenant", tenantId)], cancellationToken);
        await db.SecurityWorkspaces.Where(x => x.TenantId == tenantId).ExecuteUpdateAsync(u => u.SetProperty(x => x.Version, Version), cancellationToken);
        await job.GuardAsync(db, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    // The element-wise sum of a rank-count array column of x over a group.
    private static string SumRanksSql(string column) =>
        $"ARRAY[{string.Join(", ", Enumerable.Range(1, 6).Select(i => $"sum(x.\"{column}\"[{i}])"))}]::integer[]";

    private static NpgsqlParameter[] Parameters(Guid? tenantId, long? repositoryId) =>
    [
        new("tenant", NpgsqlDbType.Uuid) { Value = (object?)tenantId ?? DBNull.Value },
        new("repository", NpgsqlDbType.Bigint) { Value = (object?)repositoryId ?? DBNull.Value }
    ];
}

/// <summary>
/// Updates one repository's rows of its tenant's security overview read model. A run that cannot get the tenant's workspace
/// row within 5 s requests itself again and completes: the request merges into the running job, which runs once more after the
/// debounce without counting a failed attempt.
/// </summary>
public sealed class SecurityOverviewExecutor(CorfedoDbContext db, JobOperations jobs) : IJobHandler<UpdateSecurityOverview>
{
    public async ValueTask<JobDisposition> RunAsync(UpdateSecurityOverview args, JobRun run, CancellationToken cancellationToken)
    {
        var tenantId = run.Tenant();
        try
        {
            await SecurityOverviewReadModel.UpdateAsync(db, run, tenantId, args.RepositoryId, cancellationToken);
        }
        catch (Exception error) when (PackageDirectoryRollup.IsLockTimeout(error))
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await SecurityOverviewReadModel.RequestAsync(db, jobs, tenantId, args.RepositoryId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        return JobResult.Completed;
    }
}

/// <summary>
/// Rebuilds a tenant's security overview read model from findings in one transaction and sets this release's version. A run
/// that cannot get the workspace row within 5 s requests itself again and completes.
/// </summary>
public sealed class SecurityOverviewRebuildExecutor(CorfedoDbContext db, JobOperations jobs) : IJobHandler<RebuildSecurityOverview>
{
    public async ValueTask<JobDisposition> RunAsync(RebuildSecurityOverview args, JobRun run, CancellationToken cancellationToken)
    {
        var tenantId = run.Tenant();
        try
        {
            await SecurityOverviewReadModel.RebuildAsync(db, run, tenantId, cancellationToken);
        }
        catch (Exception error) when (PackageDirectoryRollup.IsLockTimeout(error))
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await SecurityOverviewReadModel.RequestRebuildAsync(db, jobs, tenantId, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        return JobResult.Completed;
    }
}

/// <summary>
/// Requests the rebuild of active tenants without a workspace row or with an older version, and the update of repositories
/// of active tenants with a current one whose stamp disagrees with their state: no stamp while they count and have open or
/// uncertain findings, a stamp older than the newest change of their findings, or a stamp whose repository is missing or no
/// longer counts. Repositories marked gone or back on their forge are found here. Selection crosses tenants explicitly and
/// walks the repositories in RepositoryId order, one bounded batch and one transaction at a time. A change committed with a
/// ChangedAt older than a stamp already written is not visible here; its writer requested the update in its transaction.
/// </summary>
public sealed class SecurityOverviewReconciliationExecutor(CorfedoDbContext db, JobOperations jobs) : IJobHandler<ReconcileSecurityOverview>
{
    public const int BatchSize = 1000;

    private sealed record StaleRepository
    {
        public Guid TenantId { get; init; }
        public long RepositoryId { get; init; }
    }

    private static readonly string StaleSql = $"""
        SELECT x."TenantId", x."RepositoryId" FROM (
            SELECT r."TenantId", r."RepositoryId"
            FROM catalog.repositories r
            JOIN intelligence.security_workspaces w ON w."TenantId" = r."TenantId" AND w."Version" = {SecurityOverviewReadModel.Version}
            JOIN identity.tenants n ON n."TenantId" = r."TenantId" AND n."State" = {(int)TenantState.Active}
            LEFT JOIN intelligence.security_repositories s ON s."TenantId" = r."TenantId" AND s."RepositoryId" = r."RepositoryId"
            WHERE r."RepositoryId" > @after AND CASE
                WHEN r."Lifecycle" <> {(int)RepositoryLifecycle.Active} OR r."GoneSince" IS NOT NULL THEN s."RepositoryId" IS NOT NULL
                WHEN s."RepositoryId" IS NULL THEN EXISTS (SELECT 1 FROM intelligence.vulnerability_findings f
                    WHERE f."TenantId" = r."TenantId" AND f."RepositoryId" = r."RepositoryId"
                        AND f."Detection" IN ({(short)VulnerabilityDetection.Affected}, {(short)VulnerabilityDetection.Uncertain}) AND f."DismissalReason" IS NULL)
                ELSE (SELECT max(f."ChangedAt") FROM intelligence.vulnerability_findings f WHERE f."TenantId" = r."TenantId" AND f."RepositoryId" = r."RepositoryId")
                    > coalesce(s."FindingsChangedAt", '-infinity') END
            UNION ALL
            SELECT s."TenantId", s."RepositoryId"
            FROM intelligence.security_repositories s
            JOIN identity.tenants n ON n."TenantId" = s."TenantId" AND n."State" = {(int)TenantState.Active}
            WHERE s."RepositoryId" > @after AND NOT EXISTS (SELECT 1 FROM catalog.repositories r WHERE r."TenantId" = s."TenantId" AND r."RepositoryId" = s."RepositoryId")) x
        ORDER BY x."RepositoryId"
        LIMIT {BatchSize}
        """;

    private static readonly string RebuildSql = $"""
        SELECT n."TenantId" AS "Value"
        FROM identity.tenants n
        LEFT JOIN intelligence.security_workspaces w ON w."TenantId" = n."TenantId"
        WHERE n."State" = {(int)TenantState.Active} AND (w."TenantId" IS NULL OR w."Version" < {SecurityOverviewReadModel.Version})
        """;

    public async ValueTask<JobDisposition> RunAsync(ReconcileSecurityOverview args, JobRun run, CancellationToken cancellationToken)
    {
        var rebuilds = await db.Database.SqlQueryRaw<Guid>(RebuildSql).ToArrayAsync(cancellationToken);
        if (rebuilds.Length > 0)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await jobs.RequestForTenantsAsync(db, SecurityOverviewReadModel.RebuildDefinition, rebuilds, new(), null, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        var after = 0L;
        while (true)
        {
            var repositories = await db.Database.SqlQueryRaw<StaleRepository>(StaleSql, new NpgsqlParameter<long>("after", after)).ToArrayAsync(cancellationToken);
            if (repositories.Length == 0) return JobResult.Completed;
            await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
            {
                foreach (var x in repositories) await SecurityOverviewReadModel.RequestAsync(db, jobs, x.TenantId, x.RepositoryId, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            if (repositories.Length < BatchSize) return JobResult.Completed;
            after = repositories[^1].RepositoryId;
        }
    }
}
