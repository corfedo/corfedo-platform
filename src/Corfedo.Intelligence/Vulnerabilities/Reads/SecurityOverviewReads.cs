using Corfedo.Data.Context;
using Corfedo.Data.Entities.Intelligence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Corfedo.Intelligence.Vulnerabilities.Reads;

/// <summary>
/// The repositories an overview read counts: every repository of the tenant's read model for a caller with security read on
/// every repository (<see cref="Repositories"/> null), otherwise the caller's permitted repositories.
/// </summary>
internal sealed record SecurityOverviewScope
{
    public required Guid TenantId { get; init; }
    public required long[]? Repositories { get; init; }

    public bool All => Repositories is null;

    /// <summary>The statement of this scope's path.</summary>
    public string Pick((string All, string Restricted) sql) => All ? sql.All : sql.Restricted;

    /// <summary><c>@tenant</c>, and on the restricted path <c>@ids</c>, followed by <paramref name="more"/>.</summary>
    public NpgsqlParameter[] Parameters(params NpgsqlParameter[] more) =>
        [new NpgsqlParameter<Guid>("tenant", TenantId), .. All ? [] : new[] { new NpgsqlParameter<long[]>("ids", Repositories!) }, .. more];

    /// <summary>
    /// The statement over layer-1 rows of alias <c>x</c> for both paths: the tenant's rows, or its rows of the permitted repositories.
    /// </summary>
    public static (string All, string Restricted) Both(Func<string, string> sql) =>
        (sql("""x."TenantId" = @tenant"""), sql("""x."TenantId" = @tenant AND x."RepositoryId" = ANY(@ids)"""));
}

/// <summary>
/// The reads of the security overview's read model (<see cref="SecurityOverviewReadModel"/>). On the all-access path totals and
/// rankings come from the workspace rows, which grow with advisory and package-version keys; on the restricted path they are
/// summed from the permitted repositories' rows.
/// </summary>
internal static class SecurityOverviewReads
{
    public const int ListLength = 10;

    // Severity rank of Critical findings.
    public const short CriticalRank = 5;

    /// <summary>Whether the tenant's read model was built by this release's version; until then the overview is being prepared.</summary>
    public static Task<bool> CurrentAsync(CorfedoDbContext db, Guid tenantId, CancellationToken cancellationToken) =>
        db.SecurityWorkspaces.AnyAsync(x => x.TenantId == tenantId && x.Version == SecurityOverviewReadModel.Version, cancellationToken);

    public sealed record CountRow
    {
        public short SeverityRank { get; init; }
        public DependencyDirectness Directness { get; init; }
        public long Open { get; init; }
        public long Uncertain { get; init; }
    }

    private static readonly (string All, string Restricted) CountsSql = SecurityOverviewScope.Both(scope => $"""
        SELECT x."SeverityRank", x."Directness", sum(x."Open")::bigint AS "Open", sum(x."Uncertain")::bigint AS "Uncertain"
        FROM intelligence.security_repository_counts x WHERE {scope}
        GROUP BY x."SeverityRank", x."Directness"
        """);

    /// <summary>Open and uncertain findings per severity rank and directness.</summary>
    public static Task<CountRow[]> CountsAsync(CorfedoDbContext db, SecurityOverviewScope scope, CancellationToken cancellationToken) =>
        db.Database.SqlQueryRaw<CountRow>(scope.Pick(CountsSql), scope.Parameters()).ToArrayAsync(cancellationToken);

    public sealed record RepositoryRow
    {
        public long RepositoryId { get; init; }
        public long Open { get; init; }
    }

    private static readonly (string All, string Restricted) RepositoriesSql = SecurityOverviewScope.Both(scope => $"""
        SELECT x."RepositoryId", sum(x."Open")::bigint AS "Open" FROM intelligence.security_repository_counts x WHERE {scope} GROUP BY x."RepositoryId"
        """);

    /// <summary>Repositories with open or uncertain findings, with their open findings.</summary>
    public static Task<RepositoryRow[]> RepositoriesAsync(CorfedoDbContext db, SecurityOverviewScope scope, CancellationToken cancellationToken) =>
        db.Database.SqlQueryRaw<RepositoryRow>(scope.Pick(RepositoriesSql), scope.Parameters()).ToArrayAsync(cancellationToken);

    public sealed record AffectedRow
    {
        public long RepositoryId { get; init; }
        public string Name { get; init; } = "";
        public long Open { get; init; }
        public short[] Ranks { get; init; } = [];
        public long[] Findings { get; init; } = [];
    }

    // Repository names order ordinally; the ID breaks ties of equal names.
    private static readonly (string All, string Restricted) MostAffectedSql = SecurityOverviewScope.Both(scope => $"""
        SELECT t."RepositoryId", r."CurrentName" AS "Name", t."Open",
            (SELECT array_agg(c.rank ORDER BY c.rank) FROM (SELECT y."SeverityRank" AS rank FROM intelligence.security_repository_counts y
                WHERE y."TenantId" = @tenant AND y."RepositoryId" = t."RepositoryId" GROUP BY y."SeverityRank" HAVING sum(y."Open") > 0) c) AS "Ranks",
            (SELECT array_agg(c.open ORDER BY c.rank) FROM (SELECT y."SeverityRank" AS rank, sum(y."Open")::bigint AS open FROM intelligence.security_repository_counts y
                WHERE y."TenantId" = @tenant AND y."RepositoryId" = t."RepositoryId" GROUP BY y."SeverityRank" HAVING sum(y."Open") > 0) c) AS "Findings"
        FROM (SELECT x."RepositoryId", sum(x."Open")::bigint AS "Open" FROM intelligence.security_repository_counts x WHERE {scope}
            GROUP BY x."RepositoryId" HAVING sum(x."Open") > 0) t
        JOIN catalog.repositories r ON r."TenantId" = @tenant AND r."RepositoryId" = t."RepositoryId"
        ORDER BY t."Open" DESC, r."CurrentName" COLLATE "C", t."RepositoryId"
        LIMIT {ListLength}
        """);

    /// <summary>The repositories with the most open findings, by name on a tie, with their open findings per severity rank.</summary>
    public static Task<AffectedRow[]> MostAffectedAsync(CorfedoDbContext db, SecurityOverviewScope scope, CancellationToken cancellationToken) =>
        db.Database.SqlQueryRaw<AffectedRow>(scope.Pick(MostAffectedSql), scope.Parameters()).ToArrayAsync(cancellationToken);

    // Keys with open or uncertain findings under the alias: the workspace keys, or the permitted repositories' keys.
    private static (string All, string Restricted) Keys(string alias) =>
        ($"""intelligence.security_workspace_keys {alias} WHERE {alias}."TenantId" = @tenant""",
            $"""intelligence.security_repository_keys {alias} WHERE {alias}."TenantId" = @tenant AND {alias}."RepositoryId" = ANY(@ids)""");

    // The distinct groups of the keys are probed in advisory_groups by key, and the packages of the keys of the malware groups
    // among them are counted. Most advisory groups are malware, so a join with advisory_groups leaves the planner a parallel
    // hash join over all of them, which it can cost close to the probes although it takes ten to twenty times as long for a few
    // dozen permitted repositories.
    private static readonly (string All, string Restricted) MalwareSql = Each(Keys("x"), Keys("y"), (keys, groupKeys) => $"""
        SELECT count(*) AS "Value" FROM (SELECT DISTINCT x."Ecosystem", x."CanonicalName" FROM {keys}
            AND x."GroupId" = ANY (ARRAY(SELECT g."GroupId" FROM intelligence.advisory_groups g
                WHERE g."GroupId" = ANY (ARRAY(SELECT DISTINCT y."GroupId" FROM {groupKeys})) AND NOT g."Withdrawn"
                    AND g."Classification" = {(short)AdvisoryClassification.Malware}))) m
        """);

    /// <summary>
    /// Distinct packages with an open or uncertain finding of a malware advisory that is not withdrawn. Classification and
    /// withdrawal are read from the advisory groups, so their changes show at once.
    /// </summary>
    public static Task<long> MalwareAsync(CorfedoDbContext db, SecurityOverviewScope scope, CancellationToken cancellationToken) =>
        db.Database.SqlQueryRaw<long>(scope.Pick(MalwareSql), scope.Parameters()).SingleAsync(cancellationToken);

    public sealed record AttentionRow
    {
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
        public string Subject { get; init; } = "";
        public long GroupId { get; init; }
        public short Rank { get; init; }
        public long Repositories { get; init; }
        public long Findings { get; init; }
        public string? PackageName { get; init; }
    }

    // The ranking: highest open severity, then repositories with open findings, then group, name, version and ecosystem; on the
    // all-access path the order of the workspace keys' ranking index.
    private static readonly (string All, string Restricted) AttentionSql =
    ($"""
        SELECT x."Ecosystem", x."CanonicalName", x."Subject", x."GroupId", x."MaxRank" AS "Rank", x."Repositories"::bigint AS "Repositories",
            x."Open"::bigint AS "Findings", NULL::text AS "PackageName"
        FROM intelligence.security_workspace_keys x WHERE x."TenantId" = @tenant AND x."Open" > 0
        ORDER BY x."MaxRank" DESC, x."Repositories" DESC, x."GroupId", x."CanonicalName", x."Subject", x."Ecosystem"
        LIMIT {ListLength}
        """, $"""
        SELECT x."Ecosystem", x."CanonicalName", x."Subject", x."GroupId", max(x."MaxRank") AS "Rank", count(*) FILTER (WHERE x."Open" > 0) AS "Repositories",
            sum(x."Open")::bigint AS "Findings", min(x."PackageName") FILTER (WHERE x."Open" > 0) AS "PackageName"
        FROM intelligence.security_repository_keys x WHERE x."TenantId" = @tenant AND x."RepositoryId" = ANY(@ids)
        GROUP BY x."Ecosystem", x."CanonicalName", x."Subject", x."GroupId"
        HAVING sum(x."Open") > 0
        ORDER BY "Rank" DESC, "Repositories" DESC, "GroupId", "CanonicalName", "Subject", "Ecosystem"
        LIMIT {ListLength}
        """);

    private sealed record NameRow
    {
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
        public string Subject { get; init; } = "";
        public long GroupId { get; init; }
        public string PackageName { get; init; } = "";
    }

    // The smallest package name of a key's rows with open findings.
    private const string AttentionNamesSql = """
        SELECT x."Ecosystem", x."CanonicalName", x."Subject", x."GroupId", min(x."PackageName") AS "PackageName"
        FROM unnest(@e, @c, @s, @g) AS k(e, c, s, g)
        JOIN intelligence.security_repository_keys x ON x."TenantId" = @tenant AND x."Ecosystem" = k.e AND x."CanonicalName" = k.c AND x."Subject" = k.s
            AND x."GroupId" = k.g AND x."Open" > 0
        GROUP BY x."Ecosystem", x."CanonicalName", x."Subject", x."GroupId"
        """;

    /// <summary>The ten advisory and package-version keys that need attention, with their display names.</summary>
    public static async Task<AttentionRow[]> AttentionAsync(CorfedoDbContext db, SecurityOverviewScope scope, CancellationToken cancellationToken)
    {
        var rows = await db.Database.SqlQueryRaw<AttentionRow>(scope.Pick(AttentionSql), scope.Parameters()).ToArrayAsync(cancellationToken);
        if (!scope.All || rows.Length == 0) return rows;
        var names = (await db.Database.SqlQueryRaw<NameRow>(AttentionNamesSql, [.. scope.Parameters(KeyParameters(rows))]).ToArrayAsync(cancellationToken))
            .ToDictionary(x => (x.Ecosystem, x.CanonicalName, x.Subject, x.GroupId), x => x.PackageName);
        return [.. rows.Select(x => x with { PackageName = names.GetValueOrDefault((x.Ecosystem, x.CanonicalName, x.Subject, x.GroupId)) })];
    }

    private static NpgsqlParameter[] KeyParameters(AttentionRow[] rows) =>
    [
        new NpgsqlParameter<int[]>("e", [.. rows.Select(x => x.Ecosystem)]), new NpgsqlParameter<string[]>("c", [.. rows.Select(x => x.CanonicalName)]),
        new NpgsqlParameter<string[]>("s", [.. rows.Select(x => x.Subject)]), new NpgsqlParameter<long[]>("g", [.. rows.Select(x => x.GroupId)])
    ];

    public sealed record AttentionFinding
    {
        public long FindingId { get; init; }
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
        public string Subject { get; init; } = "";
        public long GroupId { get; init; }
    }

    // The repositories come from the layer-1 rows that hold a key with open findings, as the counts do, and their findings are
    // probed by repository, group and ecosystem through the findings' unique index: findings have no index by key, and probing
    // them by package name and version reads every finding of the package.
    private static readonly (string All, string Restricted) AttentionFindingsSql = SecurityOverviewScope.Both(scope => $"""
        SELECT f."FindingId", f."Ecosystem", f."CanonicalName", f."Subject", f."GroupId"
        FROM unnest(@e, @c, @s, @g) AS k(e, c, s, g)
        JOIN intelligence.security_repository_keys x ON {scope} AND x."Ecosystem" = k.e AND x."CanonicalName" = k.c AND x."Subject" = k.s
            AND x."GroupId" = k.g AND x."Open" > 0
        JOIN intelligence.vulnerability_findings f ON f."TenantId" = @tenant AND f."RepositoryId" = x."RepositoryId" AND f."GroupId" = k.g
            AND f."Ecosystem" = k.e AND f."CanonicalName" = k.c AND f."Subject" = k.s
            AND f."Detection" = {(short)VulnerabilityDetection.Affected} AND f."DismissalReason" IS NULL
        """);

    /// <summary>
    /// The open findings of the keys, whose matches give their fixed versions, in the repositories whose rows hold the keys with
    /// open findings: a finding opened since its repository's last run joins them with that run.
    /// </summary>
    public static Task<AttentionFinding[]> AttentionFindingsAsync(CorfedoDbContext db, SecurityOverviewScope scope, AttentionRow[] keys,
        CancellationToken cancellationToken) =>
        keys.Length == 0 ? Task.FromResult<AttentionFinding[]>([])
            : db.Database.SqlQueryRaw<AttentionFinding>(scope.Pick(AttentionFindingsSql), scope.Parameters(KeyParameters(keys))).ToArrayAsync(cancellationToken);

    public sealed record RecentRow
    {
        public long GroupId { get; init; }
        public long Findings { get; init; }
        public DateTimeOffset? Published { get; init; }
    }

    private static readonly (string All, string Restricted) RecentSql = Each(Keys("x"), keys => $"""
        SELECT x."GroupId", sum(x."Open")::bigint AS "Findings",
            (SELECT min(r."Published") FROM intelligence.advisory_group_members m JOIN intelligence.advisory_records r ON r."OsvId" = m."Token"
                WHERE m."GroupId" = x."GroupId") AS "Published"
        FROM {keys} AND x."Open" > 0
        GROUP BY x."GroupId"
        ORDER BY "Published" DESC NULLS LAST, x."GroupId" DESC
        LIMIT {ListLength}
        """);

    /// <summary>The advisory groups with open findings whose earliest record was published last.</summary>
    public static Task<RecentRow[]> RecentAsync(CorfedoDbContext db, SecurityOverviewScope scope, CancellationToken cancellationToken) =>
        db.Database.SqlQueryRaw<RecentRow>(scope.Pick(RecentSql), scope.Parameters()).ToArrayAsync(cancellationToken);

    private static (string All, string Restricted) Each((string All, string Restricted) parts, Func<string, string> sql) => (sql(parts.All), sql(parts.Restricted));

    private static (string All, string Restricted) Each((string All, string Restricted) first, (string All, string Restricted) second,
        Func<string, string, string> sql) => (sql(first.All, second.All), sql(first.Restricted, second.Restricted));
}
