using System.Globalization;
using System.Linq.Expressions;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Vulnerabilities;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Features.Fleet;
using Corfedo.Runtime.Paging;
using Corfedo.Intelligence.Advisories;
using Corfedo.Intelligence.Dependencies;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Npgsql;
using ContractEcosystem = Corfedo.Contracts.Dependencies.DependencyEcosystem;

namespace Corfedo.Intelligence.Vulnerabilities.Reads;

/// <summary>
/// Shared parts of the security reads: the visible repository set, advisory headings with member attribution, finding
/// rows and states, filters and keyset cursors, repository coverage states and advisory freshness. Every read restricts
/// findings to visible repositories before filtering, counting and paging.
/// </summary>
internal static class SecurityReadModel
{
    // A feed whose last completed run is older than three sync intervals is stale.
    private static readonly TimeSpan StaleAfter = TimeSpan.FromHours(3);

    /// <summary>
    /// Repositories where the caller has SecurityRead, with their names, without those gone from their forge except <paramref name="including"/>.
    /// </summary>
    public static async Task<Dictionary<long, string>> VisibleAsync(IApplicationAccess access, CorfedoDbContext db, CancellationToken cancellationToken,
        long? including = null)
    {
        var visible = await access.Repositories(RepositoryPermissions.SecurityRead).ToDictionaryAsync(x => x.RepositoryId, x => x.Name, cancellationToken);
        long[] ids = [.. visible.Keys];
        foreach (var gone in await db.Repositories.AsNoTracking().Where(x => ids.Contains(x.RepositoryId) && x.GoneSince != null && x.RepositoryId != including)
            .Select(x => x.RepositoryId).ToArrayAsync(cancellationToken))
            visible.Remove(gone);
        return visible;
    }

    public static SecurityFindingState State(VulnerabilityFinding x) =>
        x.Detection == VulnerabilityDetection.Resolved ? SecurityFindingState.Resolved
        : x.DismissalReason is not null ? SecurityFindingState.Dismissed
        : x.Detection == VulnerabilityDetection.Affected ? SecurityFindingState.Open : SecurityFindingState.Uncertain;

    public static IQueryable<VulnerabilityFinding> Open(IQueryable<VulnerabilityFinding> findings) =>
        findings.Where(x => x.Detection == VulnerabilityDetection.Affected && x.DismissalReason == null);

    public static IQueryable<VulnerabilityFinding> OpenCritical(IQueryable<VulnerabilityFinding> findings) =>
        Open(findings).Where(x => x.Severity == AdvisorySeverity.Critical);

    // Severity ranks order Critical (5) to None (1); 0 holds NotCalculated and Unknown, both shown as Unknown.
    public static SecuritySeverity FromRank(short rank) => rank switch
    {
        5 => SecuritySeverity.Critical, 4 => SecuritySeverity.High, 3 => SecuritySeverity.Medium, 2 => SecuritySeverity.Low, 1 => SecuritySeverity.None,
        _ => SecuritySeverity.Unknown
    };

    public static AdvisoryAttribution Attribution(string osvId, AdvisorySource source) => new()
    {
        OsvId = osvId, Database = (AdvisorySourceDatabase)source, Licence = (AdvisorySourceLicence)AdvisoryCatalogue.LicenceOf(source),
        RecordUrl = "https://osv.dev/vulnerability/" + Uri.EscapeDataString(osvId)
    };

    /// <summary>
    /// Headings of the groups. The title comes from the severity member when it has a summary, otherwise from the first
    /// active member with one, otherwise from any member with one; title and severity name their member.
    /// </summary>
    public static async Task<Dictionary<long, SecurityAdvisoryHeading>> HeadingsAsync(CorfedoDbContext db, IEnumerable<long> groupIds,
        CancellationToken cancellationToken)
    {
        long[] ids = [.. groupIds.Distinct()];
        var groups = await db.AdvisoryGroups.AsNoTracking().Where(x => ids.Contains(x.GroupId)).ToArrayAsync(cancellationToken);
        var members = (await (from m in db.AdvisoryGroupMembers
                              join r in db.AdvisoryRecords on m.Token equals r.OsvId
                              where ids.Contains(m.GroupId)
                              select new { m.GroupId, r.OsvId, r.Source, r.Summary, Active = r.Withdrawn == null && r.UnlistedAt == null })
            .AsNoTracking().ToArrayAsync(cancellationToken)).ToLookup(x => x.GroupId);
        return groups.ToDictionary(x => x.GroupId, group =>
        {
            var records = members[group.GroupId].OrderBy(x => x.OsvId, StringComparer.Ordinal).ToArray();
            var title = records.FirstOrDefault(x => x.OsvId == group.SeverityOsvId && x.Summary is not null)
                ?? records.FirstOrDefault(x => x.Active && x.Summary is not null) ?? records.FirstOrDefault(x => x.Summary is not null);
            var severity = records.FirstOrDefault(x => x.OsvId == group.SeverityOsvId);
            return new SecurityAdvisoryHeading
            {
                GroupId = group.GroupId, AdvisoryId = group.DisplayId, Title = title?.Summary, TitleSource = title is null ? null : Attribution(title.OsvId, title.Source),
                Severity = (SecuritySeverity)group.Severity, SeveritySource = severity is null ? null : Attribution(severity.OsvId, severity.Source),
                Classification = Classification(group)
            };
        });
    }

    public static SecurityClassification Classification(AdvisoryGroup group) =>
        group.Withdrawn ? SecurityClassification.Withdrawn : (SecurityClassification)group.Classification;

    /// <summary>Fixed versions of the findings' matched entries, from their SEMVER and ECOSYSTEM ranges.</summary>
    public static async Task<Dictionary<long, string[]>> FixedVersionsAsync(CorfedoDbContext db, IReadOnlyCollection<long> findingIds,
        CancellationToken cancellationToken)
    {
        long[] ids = [.. findingIds];
        var matches = await db.VulnerabilityFindingMatches.AsNoTracking().Where(x => ids.Contains(x.FindingId))
            .Select(x => new { x.FindingId, x.OsvId, x.AffectedOrdinal }).ToArrayAsync(cancellationToken);
        var fixes = await FixedByEntryAsync(db, matches.Select(x => x.OsvId), cancellationToken);
        return matches.GroupBy(x => x.FindingId).ToDictionary(g => g.Key, g => g.SelectMany(x => fixes[(x.OsvId, x.AffectedOrdinal)])
            .Distinct().Order(StringComparer.Ordinal).ToArray());
    }

    public static async Task<ILookup<(string OsvId, int AffectedOrdinal), string>> FixedByEntryAsync(CorfedoDbContext db, IEnumerable<string> osvIds,
        CancellationToken cancellationToken)
    {
        string[] records = [.. osvIds.Distinct()];
        return (await (from e in db.AdvisoryRangeEvents
                       join r in db.AdvisoryRanges on new { e.OsvId, e.AffectedOrdinal, e.RangeOrdinal } equals new { r.OsvId, r.AffectedOrdinal, r.RangeOrdinal }
                       where records.Contains(e.OsvId) && e.Kind == AdvisoryEventKind.Fixed && r.Type != AdvisoryRangeType.Git
                       select new { e.OsvId, e.AffectedOrdinal, e.Value }).AsNoTracking().ToArrayAsync(cancellationToken))
            .ToLookup(x => (x.OsvId, x.AffectedOrdinal), x => x.Value);
    }

    public static async Task<SecurityFindingRow[]> RowsAsync(CorfedoDbContext db, IReadOnlyList<VulnerabilityFinding> findings,
        IReadOnlyDictionary<long, string> names, CancellationToken cancellationToken)
    {
        var headings = await HeadingsAsync(db, findings.Select(x => x.GroupId), cancellationToken);
        var fixes = await FixedVersionsAsync(db, [.. findings.Select(x => x.FindingId)], cancellationToken);
        return [.. findings.Select(x => new SecurityFindingRow
        {
            FindingId = x.FindingId, RepositoryId = x.RepositoryId, RepositoryName = names[x.RepositoryId], Advisory = headings[x.GroupId],
            Ecosystem = (ContractEcosystem)x.Ecosystem, PackageName = x.PackageName, Origin = (SecurityFindingOrigin)x.Origin, Subject = x.Subject,
            ManifestPath = x.ManifestPath, IsDirect = x.IsDirect, Severity = (SecuritySeverity)x.Severity, FixedVersions = fixes.GetValueOrDefault(x.FindingId) ?? [],
            State = State(x), FirstDetectedAt = x.FirstDetectedAt, Revision = x.Revision
        })];
    }

    /// <summary>The groups an advisory token names: its active group and the groups merged into it.</summary>
    public static async Task<long[]> GroupsOfTokenAsync(CorfedoDbContext db, string token, CancellationToken cancellationToken)
    {
        var group = await ResolveGroupAsync(db, token, cancellationToken);
        if (group is null) return [];
        return [group.Value, .. await db.AdvisoryGroups.AsNoTracking().Where(x => x.MergedIntoGroupId == group).Select(x => x.GroupId).ToArrayAsync(cancellationToken)];
    }

    /// <summary>The active group of a member token, or of a display ID through its merge chain; null when unknown.</summary>
    public static async Task<long?> ResolveGroupAsync(CorfedoDbContext db, string token, CancellationToken cancellationToken)
    {
        if (await db.AdvisoryGroupMembers.AsNoTracking().Where(x => x.Token == token).Select(x => (long?)x.GroupId).SingleOrDefaultAsync(cancellationToken) is { } member)
            return member;
        var group = await db.AdvisoryGroups.AsNoTracking().Where(x => x.DisplayId == token).OrderBy(x => x.GroupId).FirstOrDefaultAsync(cancellationToken);
        while (group?.MergedIntoGroupId is { } next) group = await db.AdvisoryGroups.AsNoTracking().SingleAsync(x => x.GroupId == next, cancellationToken);
        return group?.State == AdvisoryGroupState.Active ? group.GroupId : null;
    }

    /// <summary>
    /// Applies the filter to findings of the named repositories. A text filter forces custom plans for the rest of the
    /// caller's transaction.
    /// </summary>
    public static async Task<IQueryable<VulnerabilityFinding>> FilterAsync(CorfedoDbContext db, IQueryable<VulnerabilityFinding> findings,
        SecurityFindingFilter filter, IReadOnlyDictionary<long, string> names, CancellationToken cancellationToken)
    {
        if (filter.States.Count > 0)
        {
            bool open = filter.States.Contains(SecurityFindingState.Open), uncertain = filter.States.Contains(SecurityFindingState.Uncertain),
                dismissed = filter.States.Contains(SecurityFindingState.Dismissed), resolved = filter.States.Contains(SecurityFindingState.Resolved);
            findings = findings.Where(x => open && x.Detection == VulnerabilityDetection.Affected && x.DismissalReason == null
                || uncertain && x.Detection == VulnerabilityDetection.Uncertain && x.DismissalReason == null
                || dismissed && x.Detection != VulnerabilityDetection.Resolved && x.DismissalReason != null
                || resolved && x.Detection == VulnerabilityDetection.Resolved);
        }
        if (filter.Severities.Count > 0)
        {
            AdvisorySeverity[] severities = [.. filter.Severities.Select(x => (AdvisorySeverity)x)];
            findings = findings.Where(x => severities.Contains(x.Severity));
        }
        if (filter.Classifications.Count > 0)
        {
            var withdrawn = filter.Classifications.Contains(SecurityClassification.Withdrawn);
            AdvisoryClassification[] classes = [.. filter.Classifications.Where(x => x != SecurityClassification.Withdrawn).Select(x => (AdvisoryClassification)x)];
            findings = findings.Where(x => db.AdvisoryGroups.Any(g => g.GroupId == x.GroupId
                && (withdrawn && g.Withdrawn || !g.Withdrawn && classes.Contains(g.Classification))));
        }
        if (filter.Ecosystem is { } ecosystem)
        {
            var value = (DependencyEcosystem)ecosystem;
            findings = findings.Where(x => x.Ecosystem == value);
            var package = filter.Package is { } name ? PackageEcosystems.CanonicalName(value, name) : null;
            if (package is not null) findings = findings.Where(x => x.CanonicalName == package);
            if (filter.Version is { } version) findings = findings.Where(x => x.Subject == version);
            if (filter.Upgrade is { } upgrade)
            {
                var groups = await UpgradeCandidates.AddressedGroupsAsync(db, value, package!, filter.Version!, upgrade, cancellationToken);
                findings = UpgradeCandidates.Concrete(Open(findings)).Where(x => groups.Contains(x.GroupId));
            }
        }
        if (filter.Advisory is { } advisory)
        {
            var groups = await GroupsOfTokenAsync(db, advisory, cancellationToken);
            findings = findings.Where(x => groups.Contains(x.GroupId));
        }
        if (filter.Query is { } query) findings = await TextAsync(db, findings, query.Trim(), names, cancellationToken);
        return findings;
    }

    // Repository names and advisory groups resolve to ID arrays first, and an empty array drops its branch, so every
    // remaining branch can use its index. Auto-prepared statements switch to generic plans, which cannot use a trigram
    // index for a parameter pattern and walk the severity index through every finding instead.
    private static async Task<IQueryable<VulnerabilityFinding>> TextAsync(CorfedoDbContext db, IQueryable<VulnerabilityFinding> findings,
        string query, IReadOnlyDictionary<long, string> names, CancellationToken cancellationToken)
    {
        string key = query.ToUpperInvariant(), end = key + "\U0010FFFF";
        var escaped = query.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
        string contains = "%" + escaped + "%", prefix = escaped + "%";
        long[] repositories = [.. names.Where(x => x.Value.Contains(query, StringComparison.OrdinalIgnoreCase)).Select(x => x.Key)];
        // The findings' groups load first: as a subquery the planner hashes every advisory group against them. A finding's
        // group may have merged into the group that now holds the members.
        long[] present = await findings.Select(x => x.GroupId).Distinct().ToArrayAsync(cancellationToken);
        long[] groups = await db.AdvisoryGroups.AsNoTracking().Where(g => present.Contains(g.GroupId))
            .Where(g => db.AdvisoryGroupMembers.Any(m => m.GroupId == (g.MergedIntoGroupId ?? g.GroupId)
                && (string.Compare(EF.Functions.Collate(m.Token.ToUpper(), "C"), key) >= 0 && string.Compare(EF.Functions.Collate(m.Token.ToUpper(), "C"), end) < 0
                    || db.AdvisoryRecords.Any(r => r.OsvId == m.Token && r.Summary != null && EF.Functions.ILike(r.Summary, contains, "\\")))))
            .Select(g => g.GroupId).ToArrayAsync(cancellationToken);
        Expression<Func<VulnerabilityFinding, bool>> match = x => EF.Functions.ILike(x.ManifestPath, contains, "\\")
            || EF.Functions.ILike(x.PackageName, contains, "\\") || EF.Functions.ILike(x.Subject, prefix, "\\");
        if (repositories.Length > 0) match = Or(match, x => repositories.Contains(x.RepositoryId));
        if (groups.Length > 0) match = Or(match, x => groups.Contains(x.GroupId));
        await db.Database.ExecuteSqlRawAsync("SET LOCAL plan_cache_mode = force_custom_plan", cancellationToken);
        return findings.Where(match);
    }

    private static Expression<Func<T, bool>> Or<T>(Expression<Func<T, bool>> left, Expression<Func<T, bool>> right) =>
        Expression.Lambda<Func<T, bool>>(Expression.OrElse(left.Body, ReplacingExpressionVisitor.Replace(right.Parameters[0], left.Parameters[0], right.Body)),
            left.Parameters);

    /// <summary>How many rows match, counted up to one past <see cref="SecurityTotals.Cap"/>, and whether more than the cap match.</summary>
    public static async Task<(long Total, bool Capped)> TotalAsync<T>(IQueryable<T> rows, CancellationToken cancellationToken)
    {
        var count = await rows.Take(SecurityTotals.Cap + 1).CountAsync(cancellationToken);
        return (Math.Min(count, SecurityTotals.Cap), count > SecurityTotals.Cap);
    }

    /// <summary>
    /// One page of findings in the sort's order with a keyset cursor: severity (highest first), newest first detection,
    /// or repository name; ties fall to the newest finding.
    /// </summary>
    public static async Task<(VulnerabilityFinding[] Page, string? Next)> PageAsync(CorfedoDbContext db, IQueryable<VulnerabilityFinding> findings,
        SecurityFindingSort sort, string? cursor, int limit, CancellationToken cancellationToken)
    {
        var after = cursor is null ? null : Decode(cursor, sort);
        VulnerabilityFinding[] rows;
        string Next(VulnerabilityFinding last, string? name) => sort switch
        {
            SecurityFindingSort.Severity => Encode(sort, last.SeverityRank.ToString(CultureInfo.InvariantCulture), last.FindingId),
            SecurityFindingSort.Newest => Encode(sort, last.FirstDetectedAt.UtcTicks.ToString(CultureInfo.InvariantCulture), last.FindingId),
            _ => Encode(sort, $"{name}\n{last.RepositoryId.ToString(CultureInfo.InvariantCulture)}", last.FindingId)
        };
        switch (sort)
        {
            case SecurityFindingSort.Severity:
                if (after is { } s)
                {
                    var rank = short.Parse(s.Value, CultureInfo.InvariantCulture);
                    findings = findings.Where(x => x.SeverityRank < rank || x.SeverityRank == rank && x.FindingId < s.FindingId);
                }
                rows = await findings.OrderByDescending(x => x.SeverityRank).ThenByDescending(x => x.FindingId).Take(limit + 1).ToArrayAsync(cancellationToken);
                return (rows.Take(limit).ToArray(), rows.Length > limit ? Next(rows[limit - 1], null) : null);
            case SecurityFindingSort.Newest:
                if (after is { } n)
                {
                    var at = new DateTimeOffset(long.Parse(n.Value, CultureInfo.InvariantCulture), TimeSpan.Zero);
                    findings = findings.Where(x => x.FirstDetectedAt < at || x.FirstDetectedAt == at && x.FindingId < n.FindingId);
                }
                rows = await findings.OrderByDescending(x => x.FirstDetectedAt).ThenByDescending(x => x.FindingId).Take(limit + 1).ToArrayAsync(cancellationToken);
                return (rows.Take(limit).ToArray(), rows.Length > limit ? Next(rows[limit - 1], null) : null);
            default:
                var named = from x in findings join r in db.Repositories on x.RepositoryId equals r.RepositoryId select new { Finding = x, r.CurrentName };
                if (after is { } p)
                {
                    var parts = p.Value.Split('\n');
                    var (name, repository) = (parts[0], long.Parse(parts[1], CultureInfo.InvariantCulture));
                    named = named.Where(x => string.Compare(x.CurrentName, name) > 0 || x.CurrentName == name
                        && (x.Finding.RepositoryId > repository || x.Finding.RepositoryId == repository && x.Finding.FindingId < p.FindingId));
                }
                var page = await named.OrderBy(x => x.CurrentName).ThenBy(x => x.Finding.RepositoryId).ThenByDescending(x => x.Finding.FindingId)
                    .Take(limit + 1).ToArrayAsync(cancellationToken);
                rows = [.. page.Select(x => x.Finding)];
                return (rows.Take(limit).ToArray(), page.Length > limit ? Next(rows[limit - 1], page[limit - 1].CurrentName) : null);
        }
    }

    private static string Encode(SecurityFindingSort sort, string value, long findingId) =>
        PageCursor.Encode(Listing(sort), PageCursor.Text(findingId), value);

    private static (string Value, long FindingId)? Decode(string cursor, SecurityFindingSort sort)
    {
        var fields = PageCursor.Decode(cursor, Listing(sort), 3);
        var findingId = PageCursor.Id(fields[1]);
        var valid = sort == SecurityFindingSort.Repository
            ? fields[2].Split('\n') is [_, var repository] && long.TryParse(repository, NumberStyles.None, CultureInfo.InvariantCulture, out _)
            : long.TryParse(fields[2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _);
        if (!valid) throw new OperationFailure(FailureCode.InvalidArgument, "The cursor does not belong to this listing.");
        return (fields[2], findingId);
    }

    // The listing field is the sort's number, so a cursor continues only the sort it was taken from.
    private static string Listing(SecurityFindingSort sort) => ((int)sort).ToString(CultureInfo.InvariantCulture);

    private sealed record RepositoryStateRow
    {
        public long RepositoryId { get; init; }
        public int State { get; init; }
    }

    /// <summary>
    /// The security state of each repository (in this order: not indexed, disabled, pending, failed, then from the
    /// evaluated coverage: no dependency files, not checked, actions only or scanned). Analysis is pending until the last full
    /// evaluation covers the serving build's dependency version with the current matcher. Scanned needs an evaluated subject outside GitHub
    /// Actions; evaluated workflow references alone are actions only, and dependency files without any evaluated subject are not checked.
    /// </summary>
    public static async Task<Dictionary<long, RepositorySecurityState>> StatesAsync(CorfedoDbContext db, Guid tenantId,
        IReadOnlyCollection<long> repositories, CancellationToken cancellationToken)
    {
        long[] ids = [.. repositories];
        var rows = await db.Database.SqlQueryRaw<RepositoryStateRow>(StatesSql,
            new NpgsqlParameter<Guid>("tenant", tenantId), new NpgsqlParameter<long[]>("ids", ids)).ToArrayAsync(cancellationToken);
        return rows.ToDictionary(x => x.RepositoryId, x => (RepositorySecurityState)x.State);
    }

    private const short Evaluated = (short)VulnerabilityCoverageKind.EvaluatedSubjects;

    private static readonly string StatesSql = $"""
        SELECT r."RepositoryId", CASE
                {DependencyStates.Unapplied((int)RepositorySecurityState.NotIndexed, (int)RepositorySecurityState.Disabled,
                    (int)RepositorySecurityState.Pending, (int)RepositorySecurityState.Failed)}
                WHEN x."RepositoryId" IS NULL OR x."EvaluatedBuildId" <> p."ServingBuildId" OR x."EvaluatedDependencyVersionAt" <> v."CompletedAt"
                    OR x."MatcherVersion" <> {VulnerabilityEcosystems.MatcherVersion} THEN {(int)RepositorySecurityState.Pending}
                WHEN EXISTS (SELECT 1 FROM intelligence.vulnerability_coverage c
                        WHERE c."TenantId" = r."TenantId" AND c."RepositoryId" = r."RepositoryId" AND c."Kind" = {Evaluated}
                            AND c."Ecosystem" <> {(int)DependencyEcosystem.GithubActions})
                    THEN {(int)RepositorySecurityState.Scanned}
                WHEN EXISTS (SELECT 1 FROM intelligence.vulnerability_coverage c
                        WHERE c."TenantId" = r."TenantId" AND c."RepositoryId" = r."RepositoryId" AND c."Kind" = {Evaluated})
                    THEN {(int)RepositorySecurityState.ActionsOnly}
                WHEN EXISTS (SELECT 1 FROM intelligence.dependency_files f
                        WHERE f."BuildId" = p."ServingBuildId" AND f."Kind" <> {(int)DependencyFileKind.Versions})
                    THEN {(int)RepositorySecurityState.NotChecked}
                ELSE {(int)RepositorySecurityState.NoDependencyFiles} END AS "State"
        FROM catalog.repositories r
        {DependencyStates.Joins}
        LEFT JOIN intelligence.vulnerability_projections x ON x."TenantId" = r."TenantId" AND x."RepositoryId" = r."RepositoryId"
        WHERE r."TenantId" = @tenant AND r."RepositoryId" = ANY(@ids) AND r."Lifecycle" = {(int)RepositoryLifecycle.Active}
        """;

    /// <summary>Whether the state comes from an evaluation of the serving build, so the repository's findings are current.</summary>
    public static bool Current(RepositorySecurityState state) => state >= RepositorySecurityState.NoDependencyFiles;

    /// <summary>
    /// Advisory freshness for evidence ecosystems: the feeds of their advisory ecosystems, from the feed rows the sync
    /// dispatcher keeps. A feed is a warning when disabled, failing, never completed, or completed more than three hours ago.
    /// </summary>
    // Repository counts per security state, in state order.
    public static RepositorySecurityStateCount[] Coverage(IReadOnlyDictionary<long, RepositorySecurityState> states) =>
        [.. states.Values.GroupBy(x => x).OrderBy(g => g.Key).Select(g => new RepositorySecurityStateCount { State = g.Key, Repositories = g.LongCount() })];

    // Freshness of the advisory feeds of the ecosystems evaluated in the repositories.
    public static async Task<AdvisoryFreshness> RepositoryFreshnessAsync(CorfedoDbContext db, IReadOnlyCollection<long> repositories, CancellationToken cancellationToken)
    {
        long[] ids = [.. repositories];
        var ecosystems = await db.VulnerabilityCoverage.AsNoTracking().Where(x => ids.Contains(x.RepositoryId) && x.Kind == VulnerabilityCoverageKind.EvaluatedSubjects)
            .Select(x => x.Ecosystem).Distinct().ToArrayAsync(cancellationToken);
        return await FreshnessAsync(db, ecosystems, cancellationToken);
    }

    public static async Task<AdvisoryFreshness> FreshnessAsync(CorfedoDbContext db, IEnumerable<DependencyEcosystem> ecosystems, CancellationToken cancellationToken)
    {
        var advisory = ecosystems.Select(x => VulnerabilityEcosystems.Of(x)?.Advisory).OfType<DependencyEcosystem>().ToHashSet();
        string[] names = [.. AdvisoryCatalogue.Feeds.Where(x => advisory.Contains(x.Value)).Select(x => x.Key).Order(StringComparer.Ordinal)];
        var rows = await db.AdvisoryFeeds.AsNoTracking().Where(x => names.Contains(x.Feed)).ToDictionaryAsync(x => x.Feed, StringComparer.Ordinal, cancellationToken);
        var now = await FleetDatabaseClock.ReadAsync(db, cancellationToken);
        AdvisoryFeedFreshness[] feeds = [.. names.Select(name =>
        {
            var row = rows.GetValueOrDefault(name);
            var health = row is null ? AdvisoryFeedHealth.Importing : !row.Enabled ? AdvisoryFeedHealth.Disabled
                : row.LastError is not null ? AdvisoryFeedHealth.Failing : row.LastCompletedAt is null ? AdvisoryFeedHealth.Importing : AdvisoryFeedHealth.Current;
            return new AdvisoryFeedFreshness
            {
                Feed = name, Health = health, LastCompletedAt = row?.LastCompletedAt,
                Warning = health != AdvisoryFeedHealth.Current || row!.LastCompletedAt < now - StaleAfter
            };
        })];
        return new() { OldestCompletedAt = feeds.Min(x => x.LastCompletedAt), Feeds = feeds };
    }

    /// <summary>
    /// A repository's coverage: state, evaluated build, details of the evaluated build (the evaluation's counts, the dependency
    /// gaps of ecosystems with advisories and the declared ranges partly affected by an advisory) and freshness of its ecosystems.
    /// </summary>
    public static async Task<RepositorySecurityCoverage> CoverageAsync(CorfedoDbContext db, Guid tenantId, long repositoryId, CancellationToken cancellationToken)
    {
        var state = (await StatesAsync(db, tenantId, [repositoryId], cancellationToken)).GetValueOrDefault(repositoryId, RepositorySecurityState.NotIndexed);
        var serving = await db.RepositoryPublications.AsNoTracking().Where(x => x.RepositoryId == repositoryId)
            .Select(x => x.ServingBuildId).SingleOrDefaultAsync(cancellationToken);
        var projection = await db.VulnerabilityProjections.AsNoTracking().SingleOrDefaultAsync(x => x.RepositoryId == repositoryId, cancellationToken);
        var details = await db.VulnerabilityCoverage.AsNoTracking().Where(x => x.RepositoryId == repositoryId)
            .OrderBy(x => x.Ecosystem).ThenBy(x => x.Kind).ToArrayAsync(cancellationToken);
        var gaps = projection?.EvaluatedBuildId is not { } evaluated ? [] : await db.Database.SqlQueryRaw<DependencyGapCount>(DependencyGaps.BuildSql,
            new NpgsqlParameter<Guid>("tenant", tenantId), new NpgsqlParameter<Guid>("build", evaluated)).ToArrayAsync(cancellationToken);
        gaps = [.. gaps.Where(x => VulnerabilityEcosystems.Of(x.Ecosystem) is not null)];
        var partly = await RangeOverlaps.CountAsync(db, repositoryId, cancellationToken);
        var unresolved = await db.VulnerabilityFindings.Where(x => x.RepositoryId == repositoryId && x.Detection != VulnerabilityDetection.Resolved
            && x.DismissalReason == null).GroupBy(x => x.Detection).Select(x => new { Detection = x.Key, Count = x.LongCount() })
            .ToDictionaryAsync(x => x.Detection, x => x.Count, cancellationToken);
        return new()
        {
            State = state, ServingBuildId = serving, EvaluatedBuildId = projection?.EvaluatedBuildId, EvaluatedAt = projection?.EvaluatedAt,
            Partial = state is (RepositorySecurityState.Scanned or RepositorySecurityState.ActionsOnly)
                && (gaps.Length > 0 || details.Any(x => x.Kind != VulnerabilityCoverageKind.EvaluatedSubjects)),
            OpenFindings = unresolved.GetValueOrDefault(VulnerabilityDetection.Affected),
            UncertainFindings = unresolved.GetValueOrDefault(VulnerabilityDetection.Uncertain),
            Details = [.. details.Select(x => new SecurityCoverageCount { Ecosystem = (ContractEcosystem)x.Ecosystem, Kind = Kind(x.Kind), Count = x.Count })
                .Concat(gaps.Select(x => new SecurityCoverageCount { Ecosystem = (ContractEcosystem)x.Ecosystem, Kind = Kind(x.Kind), Count = x.Files }))
                .Concat(partly.Select(x => new SecurityCoverageCount { Ecosystem = (ContractEcosystem)x.Key, Kind = SecurityCoverageKind.PartlyAffectedRanges, Count = x.Value }))
                .OrderBy(x => x.Ecosystem).ThenBy(x => x.Kind)],
            Freshness = await FreshnessAsync(db, details.Where(x => x.Kind == VulnerabilityCoverageKind.EvaluatedSubjects).Select(x => x.Ecosystem), cancellationToken)
        };
    }

    // Coverage kinds keep their names in the contract.
    private static SecurityCoverageKind Kind(Enum kind) => Enum.Parse<SecurityCoverageKind>(kind.ToString());

    public static IReadOnlyList<SecurityAffectedRange> Ranges(IEnumerable<AdvisoryRange> ranges, ILookup<(int, int), AdvisoryRangeEvent> events) =>
        [.. ranges.OrderBy(x => x.RangeOrdinal).Select(r => new SecurityAffectedRange
        {
            Kind = (AdvisoryRangeKind)r.Type,
            Events = [.. events[(r.AffectedOrdinal, r.RangeOrdinal)].OrderBy(e => e.EventOrdinal)
                .Select(e => new SecurityRangeEvent { Kind = (AdvisoryRangeEventKind)e.Kind, Value = e.Value })]
        })];

    /// <summary>Affected entries with their ranges as published and their fixed versions, in the given order.</summary>
    public static async Task<IReadOnlyList<SecurityAffectedPackage>> AffectedPackagesAsync(CorfedoDbContext db,
        IReadOnlyList<(AdvisoryAffected Entry, AdvisorySource Source)> entries, CancellationToken cancellationToken)
    {
        string[] ids = [.. entries.Select(x => x.Entry.OsvId).Distinct()];
        var ranges = (await db.AdvisoryRanges.AsNoTracking().Where(x => ids.Contains(x.OsvId)).ToArrayAsync(cancellationToken)).ToLookup(x => (x.OsvId, x.AffectedOrdinal));
        var events = (await db.AdvisoryRangeEvents.AsNoTracking().Where(x => ids.Contains(x.OsvId)).ToArrayAsync(cancellationToken)).ToLookup(x => x.OsvId);
        var fixes = await FixedByEntryAsync(db, ids, cancellationToken);
        return [.. entries.Select(x => new SecurityAffectedPackage
        {
            Source = Attribution(x.Entry.OsvId, x.Source), AffectedOrdinal = x.Entry.AffectedOrdinal,
            OsvEcosystem = x.Entry.OsvEcosystem, Ecosystem = (ContractEcosystem?)x.Entry.Ecosystem, Name = x.Entry.Name,
            Ranges = Ranges(ranges[(x.Entry.OsvId, x.Entry.AffectedOrdinal)], events[x.Entry.OsvId].ToLookup(e => (e.AffectedOrdinal, e.RangeOrdinal))),
            Versions = x.Entry.Versions, FixedVersions = [.. fixes[(x.Entry.OsvId, x.Entry.AffectedOrdinal)].Distinct().Order(StringComparer.Ordinal)]
        })];
    }
}
