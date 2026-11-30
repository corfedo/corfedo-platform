using System.Data;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Features.Fleet;
using Corfedo.Intelligence.Versioning;
using Corfedo.Runtime.Scheduling;
using Corfedo.Work;
using Corfedo.Intelligence.Vulnerabilities.Analysis;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Intelligence.Vulnerabilities;

public sealed record EvaluateUpgrades;

/// <summary>Fixed batch size of upgrade evaluation, not configured; tests construct smaller ones.</summary>
public sealed record UpgradeEvaluationLimits
{
    // Package versions evaluated and written per run, in one transaction.
    public int VersionsPerRun { get; init; } = 2000;
}

/// <summary>
/// The installation's upgrade evaluation job. Vulnerability analysis requests it when a chunk makes a finding affected,
/// and the periodic vulnerability reconciliation requests it as the backstop for advisory and matcher changes.
/// </summary>
public static class UpgradeEvaluationJob
{
    public static readonly JobDefinition<EvaluateUpgrades> Definition = JobDefinition.Create<EvaluateUpgrades>("intelligence.upgrade-evaluation",
        policy: new() { Attempts = 5 });

    // One outstanding evaluation, 10 seconds after the latest request and at most a minute after the first outstanding one.
    internal static async Task RequestAsync(CorfedoDbContext db, JobOperations jobs, CancellationToken cancellationToken) =>
        await jobs.RequestAsync(db.Database.WorkTransaction(), Definition, new(), Schedule.Debounce(TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1)),
            new() { MergeKey = "upgrades" }, cancellationToken);
}

/// <summary>
/// Evaluates the upgrade candidates of package versions held by affected installed or declared-exact findings in any
/// tenant, dismissed or not. A package version is evaluated when it has no evaluation, was evaluated with another matcher
/// version, or a group with entries for its package, active at its evaluation or named by its candidates, has a newer
/// revision. Its candidates are the fixed bounds its package's active entries publish above it, in the ecosystem's order;
/// each is matched against every active entry of the package. Reads use one repeatable-read snapshot, matching runs with
/// no transaction open, and the run's evaluations replace the previous ones in one fenced transaction. A run that reaches
/// its bound requests itself; otherwise it removes the evaluations no affected finding holds.
/// Findings are selected across tenants explicitly; the stored rows name packages and advisory groups only.
/// </summary>
public sealed class UpgradeEvaluationExecutor(CorfedoDbContext db, UpgradeEvaluationLimits options, JobOperations jobs) : IJobHandler<EvaluateUpgrades>
{
    private sealed record VersionRow
    {
        public int Ecosystem { get; init; }
        public string CanonicalName { get; init; } = "";
        public string Version { get; init; } = "";
    }

    // Held package versions, with the finding ecosystem mapped to its advisory ecosystem for the group checks. A name and
    // version too long together for the evaluation's primary-key btree entry are not evaluated and stay pending.
    private static readonly string HeldSql = $"""
        SELECT DISTINCT f."Ecosystem", f."CanonicalName", f."Subject" AS "Version", s."Advisory"
        FROM intelligence.vulnerability_findings f
        JOIN unnest(@ecosystems, @advisories) AS s("Ecosystem", "Advisory") ON s."Ecosystem" = f."Ecosystem"
        WHERE f."Detection" = {(short)VulnerabilityDetection.Affected}
            AND f."Origin" IN ({(short)VulnerabilityOrigin.Installed}, {(short)VulnerabilityOrigin.Declared})
            AND octet_length(f."CanonicalName") + octet_length(f."Subject") <= {MaximumKeyBytes}
        """;

    private const int MaximumKeyBytes = 2400;

    private static readonly string StaleSql = $"""
        SELECT h."Ecosystem", h."CanonicalName", h."Version"
        FROM ({HeldSql}) h
        LEFT JOIN intelligence.upgrade_evaluations e
            ON e."Ecosystem" = h."Ecosystem" AND e."CanonicalName" = h."CanonicalName" AND e."Version" = h."Version"
        WHERE e."Ecosystem" IS NULL OR e."MatcherVersion" <> {VulnerabilityEcosystems.MatcherVersion}
            OR EXISTS (SELECT 1 FROM intelligence.advisory_affected a
                JOIN intelligence.advisory_group_members m ON m."Token" = a."OsvId"
                JOIN intelligence.advisory_groups g ON g."GroupId" = m."GroupId"
                WHERE a."Ecosystem" = h."Advisory" AND a."CanonicalName" = h."CanonicalName" AND g."Revision" > e."EvaluatedRevision")
            OR EXISTS (SELECT 1 FROM intelligence.advisory_groups g WHERE g."GroupId" = ANY(e."ActiveGroups") AND g."Revision" > e."EvaluatedRevision")
            OR EXISTS (SELECT 1 FROM intelligence.upgrade_candidates c
                JOIN intelligence.advisory_groups g ON g."GroupId" = ANY(c."SourceGroups" || c."AffectingGroups" || c."UncertainGroups")
                WHERE c."Ecosystem" = e."Ecosystem" AND c."CanonicalName" = e."CanonicalName" AND c."Version" = e."Version"
                    AND g."Revision" > e."EvaluatedRevision")
        ORDER BY h."Ecosystem", h."CanonicalName", h."Version"
        LIMIT @limit
        """;

    private static readonly string PruneSql = $"""
        DELETE FROM intelligence.upgrade_evaluations e
        WHERE NOT EXISTS (SELECT 1 FROM intelligence.vulnerability_findings f
            WHERE f."Ecosystem" = e."Ecosystem" AND f."CanonicalName" = e."CanonicalName" AND f."Subject" = e."Version"
                AND f."Detection" = {(short)VulnerabilityDetection.Affected}
                AND f."Origin" IN ({(short)VulnerabilityOrigin.Installed}, {(short)VulnerabilityOrigin.Declared}))
        """;

    public async ValueTask<JobDisposition> RunAsync(EvaluateUpgrades args, JobRun run, CancellationToken cancellationToken)
    {
        VersionRow[] stale;
        long revision;
        AdvisoryCandidates candidates;
        await using (var read = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken))
        {
            await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", cancellationToken);
            revision = await VulnerabilityAnalysis.MaxRevisionAsync(db, cancellationToken);
            int[] ecosystems = [.. VulnerabilityEcosystems.Supported.Keys.Select(x => (int)x)];
            int[] advisories = [.. VulnerabilityEcosystems.Supported.Values.Select(x => (int)x.Advisory)];
            stale = await db.Database.SqlQueryRaw<VersionRow>(StaleSql, new Npgsql.NpgsqlParameter<int[]>("ecosystems", ecosystems),
                new Npgsql.NpgsqlParameter<int[]>("advisories", advisories), new Npgsql.NpgsqlParameter<int>("limit", options.VersionsPerRun + 1))
                .ToArrayAsync(cancellationToken);
            candidates = await VulnerabilityEvidence.CandidatesAsync(db, stale.Take(options.VersionsPerRun)
                .Select(x => (VulnerabilityEcosystems.Of((DependencyEcosystem)x.Ecosystem)!.Advisory, x.CanonicalName)), null, cancellationToken);
            await read.CommitAsync(cancellationToken);
        }

        if (stale.Length > 0)
        {
            var batch = stale.Take(options.VersionsPerRun).ToArray();
            var matcher = new VulnerabilityMatcher();
            var evaluations = batch.Select(x => Evaluate((DependencyEcosystem)x.Ecosystem, x.CanonicalName, x.Version, candidates, matcher, revision)).ToArray();
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var now = await FleetDatabaseClock.ReadAsync(db, cancellationToken);
            int[] ecosystems = [.. batch.Select(x => x.Ecosystem)];
            string[] names = [.. batch.Select(x => x.CanonicalName)];
            string[] versions = [.. batch.Select(x => x.Version)];
            // Candidates cascade with their evaluation.
            await db.Database.ExecuteSqlAsync($"""
                DELETE FROM intelligence.upgrade_evaluations e USING unnest({ecosystems}, {names}, {versions}) AS k("Ecosystem", "CanonicalName", "Version")
                WHERE e."Ecosystem" = k."Ecosystem" AND e."CanonicalName" = k."CanonicalName" AND e."Version" = k."Version"
                """, cancellationToken);
            foreach (var (evaluation, _) in evaluations) evaluation.EvaluatedAt = now;
            db.UpgradeEvaluations.AddRange(evaluations.Select(x => x.Evaluation));
            db.UpgradeCandidates.AddRange(evaluations.SelectMany(x => x.Candidates));
            await run.GuardAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            db.ChangeTracker.Clear();
        }

        await using (var transaction = await db.Database.BeginTransactionAsync(cancellationToken))
        {
            // Requested while this run holds the job, the request becomes exactly one follow-up run.
            if (stale.Length > options.VersionsPerRun) await UpgradeEvaluationJob.RequestAsync(db, jobs, cancellationToken);
            else
            {
                await run.GuardAsync(db, cancellationToken);
                await db.Database.ExecuteSqlRawAsync(PruneSql, cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
        }
        return JobResult.Completed;
    }

    // Installed and declared versions share the evaluation: the matcher decides both with the same comparison, and only
    // the match kind it reports differs. A version the ordering cannot read is evaluated with no candidates.
    internal static (UpgradeEvaluation Evaluation, UpgradeCandidate[] Candidates) Evaluate(DependencyEcosystem ecosystem, string canonicalName, string version,
        AdvisoryCandidates candidates, VulnerabilityMatcher matcher, long revision)
    {
        var rules = VulnerabilityEcosystems.Of(ecosystem)!;
        var scheme = rules.Ordering.Ecosystem;
        var entries = candidates.ByKey.GetValueOrDefault((rules.Advisory, canonicalName)) ?? [];
        var evaluation = new UpgradeEvaluation
        {
            Ecosystem = ecosystem, CanonicalName = canonicalName, Version = version, ActiveGroups = [.. entries.Select(x => x.GroupId).Distinct().Order()],
            EvaluatedRevision = revision, MatcherVersion = VulnerabilityEcosystems.MatcherVersion
        };
        if (scheme.Parse(version) is not { } current) return (evaluation, []);
        var bounds = entries.SelectMany(x => Fixed(x.Entry).Select(fix => (Fix: fix, x.GroupId)))
            .GroupBy(x => x.Fix, StringComparer.Ordinal)
            .Select(g => (Text: g.Key, Parsed: scheme.Parse(g.Key), Groups: g.Select(x => x.GroupId).Distinct().Order().ToArray()))
            .Where(x => x.Parsed is not null && scheme.Compare(x.Parsed, current) > 0)
            .OrderBy(x => x.Parsed, Comparer<object?>.Create((a, b) => scheme.Compare(a!, b!))).ThenBy(x => x.Text, StringComparer.Ordinal)
            .ToArray();
        var subject = new VulnerabilitySubject
        {
            Ecosystem = ecosystem, CanonicalName = canonicalName, PackageName = canonicalName, ManifestPath = "", Origin = VulnerabilityOrigin.Installed,
            Subject = version, Keys = [canonicalName]
        };
        return (evaluation, [.. bounds.Select((bound, ordinal) =>
        {
            var groups = matcher.Match(subject with { Subject = bound.Text }, entries).Groups;
            return new UpgradeCandidate
            {
                Ecosystem = ecosystem, CanonicalName = canonicalName, Version = version, Ordinal = ordinal, Candidate = bound.Text, SourceGroups = bound.Groups,
                AffectingGroups = [.. groups.Where(x => x.Detection == VulnerabilityDetection.Affected).Select(x => x.GroupId)],
                UncertainGroups = [.. groups.Where(x => x.Detection == VulnerabilityDetection.Uncertain).Select(x => x.GroupId)]
            };
        })]);
    }

    private static IEnumerable<string> Fixed(OsvEntry entry) => entry.Ranges.Where(x => x.Type != AdvisoryRangeType.Git)
        .SelectMany(x => x.Events).Where(x => x.Kind == AdvisoryEventKind.Fixed).Select(x => x.Value);
}
