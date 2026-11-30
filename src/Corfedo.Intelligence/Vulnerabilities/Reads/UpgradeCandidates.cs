using Corfedo.Contracts.Vulnerabilities;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Intelligence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using ContractEcosystem = Corfedo.Contracts.Dependencies.DependencyEcosystem;

namespace Corfedo.Intelligence.Vulnerabilities.Reads;

/// <summary>
/// Upgrade candidates of the caller's open findings with a concrete version (installed or declared), from the stored
/// evaluations (<see cref="UpgradeEvaluationExecutor"/>). A candidate is eligible for a package version when one of the
/// version's finding groups publishes it as a fixed bound; a finding is addressed when its group was active at the
/// evaluation and neither affects nor may affect the candidate. The chosen candidate addresses the most findings, the
/// lowest of those on a tie; a package version whose candidates address none has no row. Package versions without an
/// evaluation by the current matcher are counted as pending.
/// </summary>
internal static class UpgradeCandidates
{
    private sealed record EvaluationRow
    {
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
        public string Version { get; init; } = "";
        public long[] ActiveGroups { get; init; } = [];
    }

    private sealed record CandidateRow
    {
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
        public string Version { get; init; } = "";
        public int Ordinal { get; init; }
        public string Candidate { get; init; } = "";
        public long[] SourceGroups { get; init; } = [];
        public long[] AffectingGroups { get; init; } = [];
        public long[] UncertainGroups { get; init; } = [];
    }

    /// <summary>Findings with a concrete version, the only ones an upgrade candidate can address.</summary>
    public static IQueryable<VulnerabilityFinding> Concrete(IQueryable<VulnerabilityFinding> findings) =>
        findings.Where(x => x.Origin == VulnerabilityOrigin.Installed || x.Origin == VulnerabilityOrigin.Declared);

    // A finding group is addressed when it was active at the evaluation and neither affects nor may affect the candidate.
    private static bool Addresses(HashSet<long> active, CandidateRow candidate, long group) =>
        active.Contains(group) && !candidate.AffectingGroups.Contains(group) && !candidate.UncertainGroups.Contains(group);

    /// <summary>
    /// The finding groups a candidate addresses for a package version, by the rule that counts them in <see cref="ListAsync"/>;
    /// empty when the version has no evaluation by the current matcher or the candidate has no row.
    /// </summary>
    public static async Task<long[]> AddressedGroupsAsync(CorfedoDbContext db, DependencyEcosystem ecosystem, string canonicalName, string version,
        string candidate, CancellationToken cancellationToken)
    {
        var evaluation = await db.Database.SqlQuery<EvaluationRow>($"""
                SELECT e."Ecosystem", e."CanonicalName", e."Version", e."ActiveGroups"
                FROM intelligence.upgrade_evaluations e
                WHERE e."Ecosystem" = {(int)ecosystem} AND e."CanonicalName" = {canonicalName} AND e."Version" = {version}
                    AND e."MatcherVersion" = {VulnerabilityEcosystems.MatcherVersion}
                """).SingleOrDefaultAsync(cancellationToken);
        var row = await db.Database.SqlQuery<CandidateRow>($"""
                SELECT c."Ecosystem", c."CanonicalName", c."Version", c."Ordinal", c."Candidate", c."SourceGroups", c."AffectingGroups", c."UncertainGroups"
                FROM intelligence.upgrade_candidates c
                WHERE c."Ecosystem" = {(int)ecosystem} AND c."CanonicalName" = {canonicalName} AND c."Version" = {version} AND c."Candidate" = {candidate}
                """).SingleOrDefaultAsync(cancellationToken);
        if (evaluation is null || row is null) return [];
        var active = evaluation.ActiveGroups.ToHashSet();
        return [.. active.Where(x => Addresses(active, row, x))];
    }

    private sealed record BoundRow
    {
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
        public string Subject { get; init; } = "";
        // The highest concrete rank and the concrete open findings of the version: no candidate's rank and addressed findings exceed them.
        public short Rank { get; init; }
        public int Open { get; init; }
        public int Installed { get; init; }
    }

    private sealed record HeldRow
    {
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
        public string Subject { get; init; } = "";
        public long GroupId { get; init; }
        public short Rank { get; init; }
        public long Findings { get; init; }
    }

    private sealed record VersionName
    {
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
        public string Subject { get; init; } = "";
        public string PackageName { get; init; } = "";
    }

    // An evaluation by the current matcher of a read model version; the model's names compare ordinally, so its side takes the
    // default collation of the evaluations' key.
    private const string EvaluatedSql = """
        EXISTS (SELECT 1 FROM intelligence.upgrade_evaluations e WHERE e."Ecosystem" = v."Ecosystem" AND e."CanonicalName" = v."CanonicalName" COLLATE "default"
            AND e."Version" = v."Subject" COLLATE "default" AND e."MatcherVersion" = @matcher)
        """;

    // Versions of supported ecosystems with concrete open findings: the workspace versions, or grouped from the permitted
    // repositories' keys. The workspace versions' derived table is flattened and its bound columns are read as stored, so the bound
    // order can follow their index.
    private static readonly (string All, string Restricted) VersionsSql =
    (
        """
        SELECT * FROM (SELECT v."Ecosystem", v."CanonicalName", v."Subject", v."ConcreteMaxRank" AS "Rank", v."ConcreteOpen" AS "Open", v."Installed"
            FROM intelligence.security_workspace_versions v WHERE v."TenantId" = @tenant AND v."Ecosystem" = ANY(@ecosystems)) v
        """,
        """
        SELECT * FROM (SELECT x."Ecosystem", x."CanonicalName", x."Subject", max(x."ConcreteMaxRank") AS "Rank", sum(x."Concrete")::integer AS "Open",
                sum(x."Installed")::integer AS "Installed"
            FROM intelligence.security_repository_keys x
            WHERE x."TenantId" = @tenant AND x."RepositoryId" = ANY(@ids) AND x."Concrete" > 0 AND x."Ecosystem" = ANY(@ecosystems)
            GROUP BY x."Ecosystem", x."CanonicalName", x."Subject") v
        """
    );

    // The next batch of evaluated versions by bound, after the last bound read.
    private static readonly (string All, string Restricted) BoundsSql = Each(VersionsSql, versions => $"""
        {versions}
        WHERE {EvaluatedSql} AND (v."Rank", v."Open", v."Ecosystem", v."CanonicalName", v."Subject") < (@rank, @open, @ecosystem, @name, @subject)
        ORDER BY v."Rank" DESC, v."Open" DESC, v."Ecosystem" DESC, v."CanonicalName" DESC, v."Subject" DESC
        LIMIT @limit
        """);

    private static readonly (string All, string Restricted) PendingSql = Each(VersionsSql, versions => $"""
        SELECT count(*) AS "Value" FROM ({versions} WHERE NOT {EvaluatedSql}) p
        """);

    // The concrete open findings of the versions per advisory group, with their highest rank.
    private static readonly (string All, string Restricted) HeldSql =
    ($"""
        SELECT x."Ecosystem", x."CanonicalName", x."Subject", x."GroupId", {SecurityOverviewReadModel.MaxRankSql("x.\"ConcreteRanks\"")} AS "Rank",
            x."Concrete"::bigint AS "Findings"
        FROM unnest(@e, @c, @s) AS k(e, c, s)
        JOIN intelligence.security_workspace_keys x ON x."TenantId" = @tenant AND x."Ecosystem" = k.e AND x."CanonicalName" = k.c AND x."Subject" = k.s
            AND x."Concrete" > 0
        """, """
        SELECT x."Ecosystem", x."CanonicalName", x."Subject", x."GroupId", max(x."ConcreteMaxRank") AS "Rank", sum(x."Concrete")::bigint AS "Findings"
        FROM unnest(@e, @c, @s) AS k(e, c, s)
        JOIN intelligence.security_repository_keys x ON x."TenantId" = @tenant AND x."Ecosystem" = k.e AND x."CanonicalName" = k.c AND x."Subject" = k.s
            AND x."Concrete" > 0 AND x."RepositoryId" = ANY(@ids)
        GROUP BY x."Ecosystem", x."CanonicalName", x."Subject", x."GroupId"
        """);

    // The smallest package name of the versions' keys with concrete open findings.
    private static readonly (string All, string Restricted) NamesSql = Each(("", """AND x."RepositoryId" = ANY(@ids)"""), scope => $"""
        SELECT x."Ecosystem", x."CanonicalName", x."Subject", min(x."PackageName") AS "PackageName"
        FROM unnest(@e, @c, @s) AS k(e, c, s)
        JOIN intelligence.security_repository_keys x ON x."TenantId" = @tenant AND x."Ecosystem" = k.e AND x."CanonicalName" = k.c AND x."Subject" = k.s
            AND x."Concrete" > 0 {scope}
        GROUP BY x."Ecosystem", x."CanonicalName", x."Subject"
        """);

    private static (string All, string Restricted) Each((string All, string Restricted) parts, Func<string, string> sql) => (sql(parts.All), sql(parts.Restricted));

    private static readonly int[] Supported = [.. Enum.GetValues<DependencyEcosystem>().Where(x => VulnerabilityEcosystems.Of(x) is not null).Select(x => (int)x)];

    /// <summary>The first batch of the walk; each further batch is twice as large.</summary>
    public const int WalkBatch = 32;

    private sealed record WalkResult
    {
        public required BoundRow Version { get; init; }
        public required string Candidate { get; init; }
        public required long Addressed { get; init; }
        public required short Rank { get; init; }
        public required long Remaining { get; init; }
    }

    /// <summary>
    /// The most severe <paramref name="limit"/> candidates of the scope's read model rows, then by findings addressed, package name
    /// and version, and the number of pending package versions. The walk reads the versions with an evaluation by the current
    /// matcher in the order of their bound (highest concrete rank, concrete open findings), in batches that double from
    /// <paramref name="batch"/> and continue after the last bound read, chooses each version's candidate, and stops once the
    /// last result is strictly better than the next version's bound; a version with an equal bound can still win on its package
    /// name. After a matcher change no version is evaluated and the walk returns nothing until the evaluations catch up.
    /// </summary>
    public static async Task<(SecurityUpgradeCandidate[] Rows, long Pending)> ListAsync(CorfedoDbContext db, SecurityOverviewScope scope, int limit,
        CancellationToken cancellationToken, int batch = WalkBatch)
    {
        NpgsqlParameter Matcher() => new NpgsqlParameter<int>("matcher", VulnerabilityEcosystems.MatcherVersion);
        NpgsqlParameter Ecosystems() => new NpgsqlParameter<int[]>("ecosystems", Supported);
        var pending = await db.Database.SqlQueryRaw<long>(scope.Pick(PendingSql), scope.Parameters(Matcher(), Ecosystems())).SingleAsync(cancellationToken);
        List<WalkResult> results = [];
        BoundRow? after = null;
        while (true)
        {
            var versions = await db.Database.SqlQueryRaw<BoundRow>(scope.Pick(BoundsSql), scope.Parameters(Matcher(), Ecosystems(),
                new NpgsqlParameter<short>("rank", after?.Rank ?? short.MaxValue), new NpgsqlParameter<int>("open", after?.Open ?? int.MaxValue),
                new NpgsqlParameter<int>("ecosystem", after?.Ecosystem ?? int.MaxValue), new NpgsqlParameter<string>("name", after?.CanonicalName ?? ""),
                new NpgsqlParameter<string>("subject", after?.Subject ?? ""), new NpgsqlParameter<int>("limit", batch))).ToArrayAsync(cancellationToken);
            if (versions.Length == 0) break;
            results.AddRange(await ChooseAsync(db, scope, versions, cancellationToken));
            results.Sort((a, b) => (b.Rank, b.Addressed).CompareTo((a.Rank, a.Addressed)));
            after = versions[^1];
            if (versions.Length < batch || results.Count >= limit && (results[limit - 1].Rank, results[limit - 1].Addressed).CompareTo((after.Rank, (long)after.Open)) > 0) break;
            batch *= 2;
        }
        if (results.Count == 0) return ([], pending);

        // Results tied with the last one kept are ranked by package name and version.
        var last = results[Math.Min(limit, results.Count) - 1];
        WalkResult[] kept = [.. results.Where(x => (x.Rank, x.Addressed).CompareTo((last.Rank, last.Addressed)) >= 0)];
        var names = (await db.Database.SqlQueryRaw<VersionName>(scope.Pick(NamesSql), scope.Parameters(VersionParameters([.. kept.Select(x => x.Version)])))
            .ToArrayAsync(cancellationToken)).ToDictionary(x => (x.Ecosystem, x.CanonicalName, x.Subject), x => x.PackageName);
        string Name(BoundRow x) => names.GetValueOrDefault((x.Ecosystem, x.CanonicalName, x.Subject)) ?? x.CanonicalName;
        return ([.. kept.OrderByDescending(x => x.Rank).ThenByDescending(x => x.Addressed).ThenBy(x => Name(x.Version), StringComparer.Ordinal)
            .ThenBy(x => x.Version.Subject, StringComparer.Ordinal).ThenBy(x => x.Version.Ecosystem).ThenBy(x => x.Version.CanonicalName, StringComparer.Ordinal)
            .Take(limit).Select(x => new SecurityUpgradeCandidate
            {
                Ecosystem = (ContractEcosystem)x.Version.Ecosystem, CanonicalName = x.Version.CanonicalName, PackageName = Name(x.Version),
                Version = x.Version.Subject, Declared = x.Version.Installed == 0, Candidate = x.Candidate, Severity = SecurityReadModel.FromRank(x.Rank),
                AddressedFindings = x.Addressed, OpenFindings = x.Version.Open, RemainingAdvisories = x.Remaining
            })], pending);
    }

    // The candidate of each version of a batch from its evaluation, candidates and concrete open findings per group.
    private static async Task<IEnumerable<WalkResult>> ChooseAsync(CorfedoDbContext db, SecurityOverviewScope scope, BoundRow[] versions,
        CancellationToken cancellationToken)
    {
        var held = (await db.Database.SqlQueryRaw<HeldRow>(scope.Pick(HeldSql), scope.Parameters(VersionParameters(versions))).ToArrayAsync(cancellationToken))
            .ToLookup(x => ((DependencyEcosystem)x.Ecosystem, x.CanonicalName, x.Subject));
        var (evaluations, candidates) = await EvaluationsAsync(db, [.. versions.Select(x => (x.Ecosystem, x.CanonicalName, x.Subject))], cancellationToken);
        return versions.Select(version =>
        {
            var key = ((DependencyEcosystem)version.Ecosystem, version.CanonicalName, version.Subject);
            return evaluations.TryGetValue(key, out var evaluation)
                && Choose(evaluation, candidates[key], [.. held[key].Select(x => (x.GroupId, x.Rank, x.Findings))]) is { } chosen
                ? new WalkResult { Version = version, Candidate = chosen.Candidate, Addressed = chosen.Addressed, Rank = chosen.Rank, Remaining = chosen.Remaining }
                : null;
        }).OfType<WalkResult>();
    }

    private static NpgsqlParameter[] VersionParameters(BoundRow[] versions) =>
    [
        new NpgsqlParameter<int[]>("e", [.. versions.Select(x => x.Ecosystem)]), new NpgsqlParameter<string[]>("c", [.. versions.Select(x => x.CanonicalName)]),
        new NpgsqlParameter<string[]>("s", [.. versions.Select(x => x.Subject)])
    ];

    // The evaluations by the current matcher and the candidates of the package versions.
    private static async Task<(Dictionary<(DependencyEcosystem, string, string), EvaluationRow> Evaluations,
        ILookup<(DependencyEcosystem, string, string), CandidateRow> Candidates)> EvaluationsAsync(CorfedoDbContext db,
        (int Ecosystem, string CanonicalName, string Subject)[] versions, CancellationToken cancellationToken)
    {
        int[] ecosystems = [.. versions.Select(x => x.Ecosystem)];
        string[] names = [.. versions.Select(x => x.CanonicalName)];
        string[] subjects = [.. versions.Select(x => x.Subject)];
        var evaluations = (await db.Database.SqlQuery<EvaluationRow>($"""
                SELECT e."Ecosystem", e."CanonicalName", e."Version", e."ActiveGroups"
                FROM unnest({ecosystems}, {names}, {subjects}) AS k("Ecosystem", "CanonicalName", "Version")
                JOIN intelligence.upgrade_evaluations e ON e."Ecosystem" = k."Ecosystem" AND e."CanonicalName" = k."CanonicalName" AND e."Version" = k."Version"
                WHERE e."MatcherVersion" = {VulnerabilityEcosystems.MatcherVersion}
                """).ToArrayAsync(cancellationToken))
            .ToDictionary(x => ((DependencyEcosystem)x.Ecosystem, x.CanonicalName, x.Version));
        var candidates = (await db.Database.SqlQuery<CandidateRow>($"""
                SELECT c."Ecosystem", c."CanonicalName", c."Version", c."Ordinal", c."Candidate", c."SourceGroups", c."AffectingGroups", c."UncertainGroups"
                FROM unnest({ecosystems}, {names}, {subjects}) AS k("Ecosystem", "CanonicalName", "Version")
                JOIN intelligence.upgrade_candidates c ON c."Ecosystem" = k."Ecosystem" AND c."CanonicalName" = k."CanonicalName" AND c."Version" = k."Version"
                """).ToArrayAsync(cancellationToken))
            .ToLookup(x => ((DependencyEcosystem)x.Ecosystem, x.CanonicalName, x.Version));
        return (evaluations, candidates);
    }

    /// <summary>
    /// A package version's candidate: among the candidates a held group publishes, the one addressing most findings, the lowest
    /// ordinal on a tie, with the highest rank of the groups it addresses and the advisories it leaves; none when no candidate
    /// addresses a finding.
    /// </summary>
    private static (string Candidate, long Addressed, short Rank, long Remaining)? Choose(EvaluationRow evaluation, IEnumerable<CandidateRow> candidates,
        IReadOnlyList<(long GroupId, short Rank, long Findings)> groups)
    {
        var active = evaluation.ActiveGroups.ToHashSet();
        var held = groups.Select(x => x.GroupId).ToHashSet();
        (string, long Addressed, short, long)? best = null;
        foreach (var candidate in candidates.Where(x => x.SourceGroups.Any(held.Contains)).OrderBy(x => x.Ordinal))
        {
            var addressed = groups.Where(x => Addresses(active, candidate, x.GroupId)).ToArray();
            var count = addressed.Sum(x => x.Findings);
            if (count > (best?.Addressed ?? 0))
                best = (candidate.Candidate, count, addressed.Max(x => x.Rank), candidate.AffectingGroups.Length + candidate.UncertainGroups.Length);
        }
        return best;
    }

    /// <summary>The candidate of every package version of <paramref name="open"/> that has one, with its rank, and the package versions
    /// still pending.</summary>
    public static async Task<(List<(SecurityUpgradeCandidate Row, short Rank)> Rows, (ContractEcosystem Ecosystem, string CanonicalName, string Version)[] Pending)> EvaluateAsync(
        CorfedoDbContext db, IQueryable<VulnerabilityFinding> open, CancellationToken cancellationToken)
    {
        // Installed orders before Declared, so the lowest origin of a group tells whether any of its findings is installed.
        var rows = await Concrete(open)
            .GroupBy(x => new { x.Ecosystem, x.CanonicalName, x.Subject, x.GroupId })
            .Select(g => new
            {
                g.Key.Ecosystem, g.Key.CanonicalName, g.Key.Subject, g.Key.GroupId, PackageName = g.Min(x => x.PackageName), Rank = g.Max(x => x.SeverityRank),
                Findings = g.LongCount(), Origin = g.Min(x => x.Origin)
            })
            .ToArrayAsync(cancellationToken);
        var versions = rows.Where(x => VulnerabilityEcosystems.Of(x.Ecosystem) is not null).GroupBy(x => (x.Ecosystem, x.CanonicalName, x.Subject)).ToArray();
        var (evaluations, candidates) = await EvaluationsAsync(db, [.. versions.Select(x => ((int)x.Key.Ecosystem, x.Key.CanonicalName, x.Key.Subject))],
            cancellationToken);

        List<(SecurityUpgradeCandidate Row, short Rank)> results = [];
        foreach (var version in versions)
        {
            if (!evaluations.TryGetValue(version.Key, out var evaluation)
                || Choose(evaluation, candidates[version.Key], [.. version.Select(x => (x.GroupId, x.Rank, x.Findings))]) is not { } chosen)
                continue;
            var declared = version.Min(x => x.Origin) == VulnerabilityOrigin.Declared;
            results.Add((new SecurityUpgradeCandidate
            {
                Ecosystem = (ContractEcosystem)version.Key.Ecosystem,
                CanonicalName = version.Key.CanonicalName,
                PackageName = version.Select(x => x.PackageName).Min(StringComparer.Ordinal) ?? version.Key.CanonicalName,
                Version = version.Key.Subject, Declared = declared, Candidate = chosen.Candidate, Severity = SecurityReadModel.FromRank(chosen.Rank),
                AddressedFindings = chosen.Addressed, OpenFindings = version.Sum(x => x.Findings), RemainingAdvisories = chosen.Remaining
            }, chosen.Rank));
        }
        return (results, [.. versions.Where(x => !evaluations.ContainsKey(x.Key)).Select(x => ((ContractEcosystem)x.Key.Ecosystem, x.Key.CanonicalName, x.Key.Subject))]);
    }
}
