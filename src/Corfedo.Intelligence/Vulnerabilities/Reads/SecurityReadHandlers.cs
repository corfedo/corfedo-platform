using System.Data;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Vulnerabilities;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Features.Fleet;
using Corfedo.Intelligence.Dependencies;
using Corfedo.Intelligence.Weaknesses;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Paging;
using Corfedo.Intelligence.Dependencies.Lockfiles;
using Corfedo.Intelligence.Vulnerabilities.Analysis;
using Microsoft.EntityFrameworkCore;
using ContractDismissal = Corfedo.Contracts.Vulnerabilities.VulnerabilityDismissalReason;
using ContractEcosystem = Corfedo.Contracts.Dependencies.DependencyEcosystem;

namespace Corfedo.Intelligence.Vulnerabilities.Reads;

/// <summary>
/// Open critical findings over visible repositories from the security overview's read model, without the rest of the overview;
/// a caller with security read on every repository reads the tenant's counts.
/// </summary>
public sealed class CountCriticalFindingsHandler(CorfedoDbContext db, IApplicationAccess access, ICurrentActor actor)
    : IOperationHandler<CountCriticalFindingsRequest, CountCriticalFindingsResponse>
{
    public async ValueTask<CountCriticalFindingsResponse> Handle(CountCriticalFindingsRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var all = await access.CoversAllRepositoriesAsync(RepositoryPermissions.SecurityRead, cancellationToken);
        var scope = new SecurityOverviewScope
        {
            TenantId = actor.TenantId, Repositories = all ? null : [.. (await SecurityReadModel.VisibleAsync(access, db, cancellationToken)).Keys]
        };
        if (!await SecurityOverviewReads.CurrentAsync(db, actor.TenantId, cancellationToken)) return new() { OpenFindings = 0, Preparing = true };
        // The counts statement gets a plan for the permitted array's size.
        if (!all) await db.Database.ExecuteSqlRawAsync("SET LOCAL plan_cache_mode = force_custom_plan", cancellationToken);
        var counts = await SecurityOverviewReads.CountsAsync(db, scope, cancellationToken);
        return new() { OpenFindings = counts.Where(x => x.SeverityRank == SecurityOverviewReads.CriticalRank).Sum(x => x.Open), Preparing = false };
    }
}

/// <summary>
/// The workspace overview over visible repositories. Counts name their unit: findings, repositories or advisory groups.
/// Open means affected and not dismissed; needs attention groups open findings by advisory and package version. Counts and
/// rankings come from the security overview's read model, which follows the last run of each repository: a caller with
/// security read on every repository reads the workspace rows, any other caller sums the permitted repositories' rows.
/// Coverage, clean repositories, fixed versions, headings and classification are read live. Until the tenant's read model has
/// this release's version the overview reports that it is being prepared, with coverage and freshness only.
/// </summary>
public sealed class GetSecurityOverviewHandler(CorfedoDbContext db, IApplicationAccess access, ICurrentActor actor)
    : IOperationHandler<GetSecurityOverviewRequest, GetSecurityOverviewResponse>
{
    public async ValueTask<GetSecurityOverviewResponse> Handle(GetSecurityOverviewRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var visible = await SecurityReadModel.VisibleAsync(access, db, cancellationToken);
        long[] ids = [.. visible.Keys];
        var all = await access.CoversAllRepositoriesAsync(RepositoryPermissions.SecurityRead, cancellationToken);
        var states = await SecurityReadModel.StatesAsync(db, actor.TenantId, ids, cancellationToken);
        var freshness = await SecurityReadModel.RepositoryFreshnessAsync(db, ids, cancellationToken);
        if (!await SecurityOverviewReads.CurrentAsync(db, actor.TenantId, cancellationToken))
        {
            return new()
            {
                OpenFindings = 0,
                UncertainFindings = 0,
                AffectedRepositories = 0,
                CriticalFindings = 0,
                Coverage = SecurityReadModel.Coverage(states),
                CleanRepositories = 0,
                Freshness = freshness,
                NeedsAttention = [],
                MostAffectedRepositories = [],
                RecentAdvisories = [],
                Severities = [],
                Directness = new() { Direct = 0, Transitive = 0, Unknown = 0 },
                MalwarePackages = 0,
                UpgradeCandidates = [],
                UpgradeCandidatesPending = 0,
                Preparing = true,
            };
        }

        // The coverage statement is slower under custom plans; the array statements after it get plans for the permitted array's size.
        if (!all) await db.Database.ExecuteSqlRawAsync("SET LOCAL plan_cache_mode = force_custom_plan", cancellationToken);
        var scope = new SecurityOverviewScope { TenantId = actor.TenantId, Repositories = all ? null : ids };

        var counts = await SecurityOverviewReads.CountsAsync(db, scope, cancellationToken);
        var repositories = await SecurityOverviewReads.RepositoriesAsync(db, scope, cancellationToken);
        var unresolved = repositories.Select(x => x.RepositoryId).ToHashSet();
        var mostAffected = await SecurityOverviewReads.MostAffectedAsync(db, scope, cancellationToken);
        var malware = await SecurityOverviewReads.MalwareAsync(db, scope, cancellationToken);
        var attention = await SecurityOverviewReads.AttentionAsync(db, scope, cancellationToken);
        var attentionFindings = await SecurityOverviewReads.AttentionFindingsAsync(db, scope, attention, cancellationToken);
        var fixes = await SecurityReadModel.FixedVersionsAsync(db, [.. attentionFindings.Select(x => x.FindingId)], cancellationToken);
        var recent = await SecurityOverviewReads.RecentAsync(db, scope, cancellationToken);
        var (upgrades, pendingUpgrades) = await UpgradeCandidates.ListAsync(db, scope, SecurityOverviewReads.ListLength, cancellationToken);
        var headings = await SecurityReadModel.HeadingsAsync(db, attention.Select(x => x.GroupId).Concat(recent.Select(x => x.GroupId)),
            cancellationToken);

        return new()
        {
            OpenFindings = counts.Sum(x => x.Open),
            UncertainFindings = counts.Sum(x => x.Uncertain),
            AffectedRepositories = repositories.LongCount(x => x.Open > 0),
            CriticalFindings = counts.Where(x => x.SeverityRank == SecurityOverviewReads.CriticalRank).Sum(x => x.Open),
            Severities = Severities(counts.Select(x => (x.SeverityRank, x.Open))),
            Directness = new()
            {
                Direct = counts.Where(x => x.Directness == DependencyDirectness.Direct).Sum(x => x.Open),
                Transitive = counts.Where(x => x.Directness == DependencyDirectness.Transitive).Sum(x => x.Open),
                Unknown = counts.Where(x => x.Directness == DependencyDirectness.Unknown).Sum(x => x.Open),
            },
            MalwarePackages = malware,
            UpgradeCandidates = upgrades,
            UpgradeCandidatesPending = pendingUpgrades,
            Coverage = SecurityReadModel.Coverage(states),
            CleanRepositories = states.LongCount(x => x.Value == RepositorySecurityState.Scanned && !unresolved.Contains(x.Key)),
            Freshness = freshness,
            NeedsAttention = [.. attention.Select(x => new SecurityAttentionGroup
            {
                Advisory = headings[x.GroupId],
                Ecosystem = (ContractEcosystem)x.Ecosystem,
                PackageName = x.PackageName ?? x.CanonicalName,
                Subject = x.Subject,
                Severity = SecurityReadModel.FromRank(x.Rank),
                Repositories = x.Repositories,
                Findings = x.Findings,
                FixedVersions = [.. attentionFindings
                    .Where(f => f.GroupId == x.GroupId && f.Ecosystem == x.Ecosystem && f.CanonicalName == x.CanonicalName && f.Subject == x.Subject)
                    .SelectMany(f => fixes.GetValueOrDefault(f.FindingId) ?? []).Distinct().Order(StringComparer.Ordinal)],
            })],
            MostAffectedRepositories = [.. mostAffected.Select(x => new SecurityRepositoryCount
            {
                RepositoryId = x.RepositoryId,
                Name = x.Name,
                OpenFindings = x.Open,
                Severities = Severities(x.Ranks.Zip(x.Findings)),
            })],
            RecentAdvisories = [.. recent.Select(x => new SecurityRecentAdvisory
            {
                Advisory = headings[x.GroupId],
                Published = x.Published,
                OpenFindings = x.Findings,
            })],
            Preparing = false,
        };
    }

    // Counts per displayed severity from Critical to Unknown, without empty bands.
    private static SecuritySeverityCount[] Severities(IEnumerable<(short Rank, long Findings)> counts) =>
        [.. counts.GroupBy(x => x.Rank).Where(g => g.Sum(x => x.Findings) > 0).OrderByDescending(g => g.Key)
            .Select(g => new SecuritySeverityCount { Severity = SecurityReadModel.FromRank(g.Key), Findings = g.Sum(x => x.Findings) })];
}

/// <summary>The overview's coverage states and advisory freshness over visible repositories.</summary>
public sealed class GetSecurityOverviewCoverageHandler(CorfedoDbContext db, IApplicationAccess access, ICurrentActor actor)
    : IOperationHandler<GetSecurityOverviewCoverageRequest, GetSecurityOverviewCoverageResponse>
{
    public async ValueTask<GetSecurityOverviewCoverageResponse> Handle(GetSecurityOverviewCoverageRequest request,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        long[] ids = [.. (await SecurityReadModel.VisibleAsync(access, db, cancellationToken)).Keys];
        var states = await SecurityReadModel.StatesAsync(db, actor.TenantId, ids, cancellationToken);
        return new()
        {
            Coverage = SecurityReadModel.Coverage(states),
            Freshness = await SecurityReadModel.RepositoryFreshnessAsync(db, ids, cancellationToken),
        };
    }
}

/// <summary>
/// Weekly open findings over visible repositories from their finding transitions. Transitions before the first week are
/// summed into the opening count; each week adds its changes into and out of open. Weeks follow the database clock, which
/// dates the evaluations' and triage's transitions.
/// </summary>
public sealed class GetSecurityTrendHandler(CorfedoDbContext db, IApplicationAccess access, ICurrentActor actor)
    : IOperationHandler<GetSecurityTrendRequest, GetSecurityTrendResponse>
{
    // A Monday at midnight UTC, the origin of the weekly bins.
    private static readonly DateTimeOffset Monday = new(2001, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Week = TimeSpan.FromDays(7);

    private sealed record WeekRow
    {
        public DateTimeOffset Week { get; init; }
        public long Delta { get; init; }
        public long New { get; init; }
        public long FirstScan { get; init; }
        public long Resolved { get; init; }
        public long AdvisoryResolved { get; init; }
        public long Dismissed { get; init; }
        public long Reopened { get; init; }
        public long Redetected { get; init; }
    }

    public async ValueTask<GetSecurityTrendResponse> Handle(GetSecurityTrendRequest request, CancellationToken cancellationToken)
    {
        var now = await FleetDatabaseClock.ReadAsync(db, cancellationToken);
        // A range of 30 or 90 days, or a year, ending today.
        var from = request.Range switch
        {
            SecurityTrendRange.Days30 => now.AddDays(-29),
            SecurityTrendRange.Days90 => now.AddDays(-89),
            _ => now.AddMonths(-12).AddDays(1),
        };
        var first = Start(from);
        var current = Start(now);
        var opening = first - Week;
        long[] ids = [.. (await SecurityReadModel.VisibleAsync(access, db, cancellationToken)).Keys];

        const short open = (short)VulnerabilityFindingState.Open;
        var rows = (await db.Database.SqlQuery<WeekRow>($"""
            SELECT GREATEST(date_bin(interval '7 days', t."At", {Monday}), {opening}) AS "Week",
                count(*) FILTER (WHERE t."ToState" = {open}) - count(*) FILTER (WHERE t."FromState" = {open}) AS "Delta",
                count(*) FILTER (WHERE t."ToState" = {open} AND t."Cause" IN ({(short)VulnerabilityTransitionCause.Detected},
                    {(short)VulnerabilityTransitionCause.DetectedByAdvisory})) AS "New",
                count(*) FILTER (WHERE t."ToState" = {open} AND t."Cause" = {(short)VulnerabilityTransitionCause.FirstScan}) AS "FirstScan",
                count(*) FILTER (WHERE t."FromState" = {open} AND t."Cause" = {(short)VulnerabilityTransitionCause.ResolvedByBuild}) AS "Resolved",
                count(*) FILTER (WHERE t."FromState" = {open} AND t."Cause" IN ({(short)VulnerabilityTransitionCause.ResolvedByAdvisoryChange},
                    {(short)VulnerabilityTransitionCause.ResolvedByAdvisoryWithdrawal})) AS "AdvisoryResolved",
                count(*) FILTER (WHERE t."FromState" = {open} AND t."Cause" = {(short)VulnerabilityTransitionCause.Dismissed}) AS "Dismissed",
                count(*) FILTER (WHERE t."ToState" = {open} AND t."Cause" = {(short)VulnerabilityTransitionCause.Reopened}) AS "Reopened",
                count(*) FILTER (WHERE t."ToState" = {open} AND t."Cause" = {(short)VulnerabilityTransitionCause.Redetected}) AS "Redetected"
            FROM intelligence.vulnerability_finding_transitions t
            WHERE t."TenantId" = {actor.TenantId} AND t."RepositoryId" = ANY({ids})
            GROUP BY 1
            """).ToArrayAsync(cancellationToken)).ToDictionary(x => x.Week);

        var count = rows.GetValueOrDefault(opening)?.Delta ?? 0;
        List<SecurityTrendWeek> weeks = [];
        for (var start = first; start <= current; start += Week)
        {
            var row = rows.GetValueOrDefault(start) ?? new WeekRow();
            count += row.Delta;
            weeks.Add(new()
            {
                Start = start,
                Complete = start < current,
                Open = count,
                New = row.New,
                FirstScan = row.FirstScan,
                Resolved = row.Resolved,
                AdvisoryResolved = row.AdvisoryResolved,
                Dismissed = row.Dismissed,
                Reopened = row.Reopened,
                Redetected = row.Redetected,
                Other = row.Delta - (row.New + row.FirstScan + row.Redetected + row.Reopened - row.Resolved - row.AdvisoryResolved - row.Dismissed),
            });
        }

        // Transitions before the range fold into the opening week's row, so any row means history.
        return new() { Weeks = weeks, HasHistory = rows.Count > 0 };
    }

    // The Monday, at midnight UTC, of the week holding the instant.
    private static DateTimeOffset Start(DateTimeOffset at)
    {
        var day = new DateTimeOffset(at.UtcDateTime.Date, TimeSpan.Zero);
        // DayOfWeek counts from Sunday; shifted by six, Monday is day zero.
        return day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
    }
}

/// <summary>The findings queue over visible repositories; a repository filter outside the visible set yields nothing.</summary>
public sealed class ListSecurityFindingsHandler(CorfedoDbContext db, IApplicationAccess access, ICurrentActor actor)
    : IOperationHandler<ListSecurityFindingsRequest, ListSecurityFindingsResponse>
{
    public async ValueTask<ListSecurityFindingsResponse> Handle(ListSecurityFindingsRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var visible = await SecurityReadModel.VisibleAsync(access, db, cancellationToken, request.RepositoryId);
        long[] ids = request.RepositoryId is { } repository ? visible.ContainsKey(repository) ? [repository] : [] : [.. visible.Keys];
        var findings = await SecurityReadModel.FilterAsync(db, db.VulnerabilityFindings.AsNoTracking().Where(x => ids.Contains(x.RepositoryId)),
            request.Filter, visible, cancellationToken);
        var (total, capped) = await SecurityReadModel.TotalAsync(findings, cancellationToken);
        var (page, next) = await SecurityReadModel.PageAsync(db, findings, request.Sort, request.Cursor, request.Limit, cancellationToken);
        return new()
        {
            Findings = await SecurityReadModel.RowsAsync(db, page, visible, cancellationToken),
            NextCursor = next,
            Total = total,
            TotalCapped = capped,
            Coverage = request.Cursor is null
                ? SecurityReadModel.Coverage(await SecurityReadModel.StatesAsync(db, actor.TenantId, ids, cancellationToken))
                : [],
        };
    }
}

/// <summary>The findings queue of one repository with its security coverage.</summary>
public sealed class ListRepositorySecurityFindingsHandler(CorfedoDbContext db, OperationAccess operation, ICurrentActor actor)
    : IOperationHandler<ListRepositorySecurityFindingsRequest, ListRepositorySecurityFindingsResponse>
{
    public async ValueTask<ListRepositorySecurityFindingsResponse> Handle(ListRepositorySecurityFindingsRequest request,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var names = new Dictionary<long, string> { [request.RepositoryId] = operation.Repository.Name };
        var findings = await SecurityReadModel.FilterAsync(db,
            db.VulnerabilityFindings.AsNoTracking().Where(x => x.RepositoryId == request.RepositoryId), request.Filter, names, cancellationToken);
        var (total, capped) = await SecurityReadModel.TotalAsync(findings, cancellationToken);
        var (page, next) = await SecurityReadModel.PageAsync(db, findings, request.Sort, request.Cursor, request.Limit, cancellationToken);
        return new()
        {
            Findings = await SecurityReadModel.RowsAsync(db, page, names, cancellationToken),
            NextCursor = next,
            Total = total,
            TotalCapped = capped,
            Coverage = await SecurityReadModel.CoverageAsync(db, actor.TenantId, request.RepositoryId, cancellationToken),
        };
    }
}

public sealed class GetRepositorySecurityCoverageHandler(CorfedoDbContext db, ICurrentActor actor)
    : IOperationHandler<GetRepositorySecurityCoverageRequest, GetRepositorySecurityCoverageResponse>
{
    public async ValueTask<GetRepositorySecurityCoverageResponse> Handle(GetRepositorySecurityCoverageRequest request,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        return new() { Coverage = await SecurityReadModel.CoverageAsync(db, actor.TenantId, request.RepositoryId, cancellationToken) };
    }
}

/// <summary>
/// One finding: its match and matched entries with attribution, its effective last seen, the repository's last full
/// evaluation with the serving build's coverage state, and while the last-seen build still serves, its instances and the
/// evidenced path; a path is never inferred. Other findings of the same advisory in the repository follow.
/// </summary>
public sealed class GetSecurityFindingHandler(CorfedoDbContext db, OperationAccess operation, ICurrentActor actor)
    : IOperationHandler<GetSecurityFindingRequest, GetSecurityFindingResponse>
{
    public async ValueTask<GetSecurityFindingResponse> Handle(GetSecurityFindingRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var finding = await db.VulnerabilityFindings.AsNoTracking()
            .SingleOrDefaultAsync(x => x.RepositoryId == request.RepositoryId && x.FindingId == request.FindingId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The finding does not exist.");
        var names = new Dictionary<long, string> { [finding.RepositoryId] = operation.Repository.Name };
        var related = await db.VulnerabilityFindings.AsNoTracking()
            .Where(x => x.RepositoryId == finding.RepositoryId && x.GroupId == finding.GroupId && x.FindingId != finding.FindingId)
            .OrderBy(x => x.FindingId).ToArrayAsync(cancellationToken);
        var rows = await SecurityReadModel.RowsAsync(db, [finding, .. related], names, cancellationToken);

        var matches = await db.VulnerabilityFindingMatches.AsNoTracking().Where(x => x.FindingId == finding.FindingId)
            .OrderBy(x => x.OsvId).ThenBy(x => x.AffectedOrdinal).ToArrayAsync(cancellationToken);
        string[] records = [.. matches.Select(x => x.OsvId).Distinct()];
        var sources = await db.AdvisoryRecords.AsNoTracking().Where(x => records.Contains(x.OsvId))
            .ToDictionaryAsync(x => x.OsvId, x => x.Source, cancellationToken);
        var ranges = (await db.AdvisoryRanges.AsNoTracking().Where(x => records.Contains(x.OsvId)).ToArrayAsync(cancellationToken))
            .ToLookup(x => x.OsvId);
        var events = (await db.AdvisoryRangeEvents.AsNoTracking().Where(x => records.Contains(x.OsvId)).ToArrayAsync(cancellationToken))
            .ToLookup(x => x.OsvId);
        var fixes = await SecurityReadModel.FixedByEntryAsync(db, records, cancellationToken);
        var modified = await (from m in db.AdvisoryGroupMembers join r in db.AdvisoryRecords on m.Token equals r.OsvId
                              where m.GroupId == finding.GroupId && r.Withdrawn == null && r.UnlistedAt == null select (DateTimeOffset?)r.Modified)
            .MaxAsync(cancellationToken);

        var projection = await db.VulnerabilityProjections.AsNoTracking()
            .SingleOrDefaultAsync(x => x.RepositoryId == finding.RepositoryId, cancellationToken);
        var (lastSeenAt, lastSeenBuild) = VulnerabilityLastSeen.Effective(finding, projection);
        var states = await SecurityReadModel.StatesAsync(db, actor.TenantId, [finding.RepositoryId], cancellationToken);
        var serving = await db.RepositoryPublications.AsNoTracking().Where(x => x.RepositoryId == finding.RepositoryId).Select(x => x.ServingBuildId)
            .SingleOrDefaultAsync(cancellationToken);
        var current = serving == lastSeenBuild && await db.DependencyProjectionVersions.AnyAsync(x => x.BuildId == lastSeenBuild
            && x.Outcome == DependencyProjectionOutcome.Applied, cancellationToken);
        var (instances, path, declarations) = current ? await EvidenceAsync(finding, lastSeenBuild, cancellationToken) : ([], null, []);
        if (finding.Origin != VulnerabilityOrigin.Installed)
        {
            // The declaring requirements of the evaluated build whose subject is the finding's, as written.
            var requirements = current ? await (from r in db.DependencyRequirements
                                                join f in db.DependencyFiles on new { r.BuildId, r.FileOrdinal } equals new { f.BuildId, f.FileOrdinal }
                                                where r.BuildId == lastSeenBuild && f.Path == finding.ManifestPath && r.FromPackageOrdinal == null
                                                    && r.Ecosystem == finding.Ecosystem && r.CanonicalName == finding.CanonicalName
                                                orderby r.RequirementOrdinal
                                                select r).AsNoTracking().ToArrayAsync(cancellationToken) : [];
            declarations = [.. requirements.Where(x => DependencyRows.Declared(x) == (finding.Origin, finding.Subject)).Take(DeclarationLimit)
                .Select(x => Declaration(finding.ManifestPath, x, introducesTransitive: false))];
        }

        var commit = await db.IndexBuilds.AsNoTracking().Where(x => x.RepositoryId == finding.RepositoryId && x.BuildId == lastSeenBuild)
            .Select(x => x.PinnedCommit).SingleOrDefaultAsync(cancellationToken);
        var dismisser = finding.DismissedBy is { } by
            ? await db.Memberships.IgnoreQueryFilters([CorfedoQueryFilters.SoftDeletion]).AsNoTracking().Where(x => x.ActorId == by)
                .Select(x => x.DisplayName).SingleOrDefaultAsync(cancellationToken)
            : null;

        return new()
        {
            Finding = rows[0],
            MatchKind = (SecurityMatchKind)finding.MatchKind,
            UncertainReason = (SecurityUncertainReason?)finding.UncertainReason,
            Resolution = (SecurityResolution?)finding.Resolution,
            ResolvedBuildId = finding.ResolvedBuildId,
            ResolvedAt = finding.ResolvedAt,
            FirstDetectedBuildId = finding.FirstDetectedBuildId,
            LastSeenBuildId = lastSeenBuild,
            LastSeenBuildServing = current,
            LastSeenAt = lastSeenAt,
            EvaluatedBuildId = projection?.EvaluatedBuildId,
            EvaluatedAt = projection?.EvaluatedAt,
            CoverageState = states.TryGetValue(finding.RepositoryId, out var state) ? state : RepositorySecurityState.NotIndexed,
            Matches = [.. matches.Where(x => sources.ContainsKey(x.OsvId)).Select(x => new SecurityMatchedEntry
            {
                Source = SecurityReadModel.Attribution(x.OsvId, sources[x.OsvId]),
                AffectedOrdinal = x.AffectedOrdinal,
                MatchKind = (SecurityMatchKind)x.MatchKind,
                RangeKind = (AdvisoryRangeKind?)x.RangeType,
                Ranges = SecurityReadModel.Ranges(ranges[x.OsvId].Where(r => r.AffectedOrdinal == x.AffectedOrdinal),
                    events[x.OsvId].ToLookup(e => (e.AffectedOrdinal, e.RangeOrdinal))),
                FixedVersions = [.. fixes[(x.OsvId, x.AffectedOrdinal)].Distinct().Order(StringComparer.Ordinal)],
            })],
            Instances = instances,
            Path = path,
            Dismissal = finding.DismissalReason is { } reason ? new()
            {
                Reason = (ContractDismissal)reason,
                Comment = finding.DismissalComment,
                DismissedBy = finding.DismissedBy!.Value,
                DismissedAt = finding.DismissedAt!.Value,
                DismissedByName = dismisser,
            } : null,
            RelatedFindings = rows[1..],
            AdvisoryModified = modified,
            CodeReadable = operation.Repository.Permissions.HasFlag(RepositoryPermissions.CodeRead),
            EvidenceCommit = string.IsNullOrEmpty(commit) ? null : commit,
            Declarations = declarations,
        };
    }

    // The finding's subject in its serving build: instances of an installed subject with the shortest evidenced chain from
    // the lockfile's roots and the declarations of the chain's direct dependency, or the declaration of a declared subject.
    private async Task<(IReadOnlyList<SecurityFindingInstance>, SecurityEvidencedPath?, IReadOnlyList<SecurityDeclaration>)> EvidenceAsync(
        VulnerabilityFinding finding, Guid build, CancellationToken cancellationToken)
    {
        var set = (await VulnerabilityEvidence.SubjectsAsync(db, [build], cancellationToken))[build];
        var identity = (finding.Ecosystem, finding.CanonicalName, finding.ManifestPath, finding.Origin, finding.Subject);
        if (set.Subjects.FirstOrDefault(x => x.Identity == identity) is not { } subject) return ([], null, []);
        if (finding.Origin != VulnerabilityOrigin.Installed)
        {
            return ([new SecurityFindingInstance { Path = finding.ManifestPath, IsDirect = true, Version = finding.Subject }],
                new SecurityEvidencedPath { Steps = [new() { Name = finding.PackageName, Version = finding.Subject }], OtherPaths = 0 }, []);
        }

        int[] ordinals = [.. subject.PackageOrdinals];
        var packages = await db.DependencyPackages.AsNoTracking().Where(x => x.BuildId == build && ordinals.Contains(x.PackageOrdinal))
            .OrderBy(x => x.PackageOrdinal).ToArrayAsync(cancellationToken);
        var instances = packages.Select(x => new SecurityFindingInstance
        {
            Path = finding.ManifestPath,
            Location = x.Location,
            IsDirect = VulnerabilitySubjects.Direct(x.Directness),
            Version = x.Version,
        }).ToArray();

        var file = packages[0].FileOrdinal;
        var lockfile = await db.DependencyFiles.AsNoTracking().SingleAsync(x => x.BuildId == build && x.FileOrdinal == file, cancellationToken);
        var all = await db.DependencyPackages.AsNoTracking().Where(x => x.BuildId == build && x.FileOrdinal == file).ToArrayAsync(cancellationToken);
        var edges = await db.DependencyRequirements.AsNoTracking()
            .Where(x => x.BuildId == build && x.FileOrdinal == file && x.ResolvedPackageOrdinal != null)
            .Select(x => new LockfileEdge
            {
                From = x.FromPackageOrdinal,
                To = x.ResolvedPackageOrdinal!.Value,
                Requirement = x.RequirementOrdinal,
                Context = x.ContextOrdinal,
            })
            .ToArrayAsync(cancellationToken);
        var contexts = (await FileContexts.LoadAsync(db, build, [file], cancellationToken)).GetValueOrDefault(file, FileContexts.None);
        var graph = LockfileGraph.Of(lockfile, contexts, all, edges);
        // The shortest chain from a lockfile root (LockfileRoots) to any instance of the subject, within one context.
        var (chains, count) = graph.Shortest([[.. graph.Roots]], ordinals.ToHashSet(), 1);
        (int[] Packages, long Others)? chain = chains.Count == 0 ? null : (chains[0].Steps, count - 1);
        if (chain is null)
        {
            // Without a chain only a direct instance names its own declaration.
            var own = packages.FirstOrDefault(x => x.Directness == DependencyDirectness.Direct);
            return (instances, null, own is null ? [] : await DeclarationsAsync(build, file, own, via: false, cancellationToken));
        }

        int[] steps = [.. chain.Value.Packages];
        var named = graph.Packages;
        return (instances, new SecurityEvidencedPath
        {
            Steps = [.. steps.Select(x => new SecurityPathStep { Name = named[x].Name, Version = named[x].Version })],
            OtherPaths = chain.Value.Others,
        }, await DeclarationsAsync(build, file, named[steps[0]], via: steps.Length > 1, cancellationToken));
    }

    // At most this many declarations are listed, for a lockfile covering many workspace manifests.
    private const int DeclarationLimit = 10;

    // Declarations of a lockfile's direct dependency in the manifests the lockfile covers (LockfileCoverage), whose own
    // requirements name the package.
    private async Task<IReadOnlyList<SecurityDeclaration>> DeclarationsAsync(Guid build, int lockfileOrdinal, DependencyPackage direct, bool via,
        CancellationToken cancellationToken)
    {
        var manifests = await db.DependencyFiles.AsNoTracking().Where(x => x.BuildId == build && x.CoveringLockfileOrdinal == lockfileOrdinal)
            .ToDictionaryAsync(x => x.FileOrdinal, x => x.Path, cancellationToken);
        int[] ordinals = [.. manifests.Keys];
        var requirements = await db.DependencyRequirements.AsNoTracking().Where(x => x.BuildId == build && ordinals.Contains(x.FileOrdinal)
            && x.FromPackageOrdinal == null && x.Ecosystem == direct.Ecosystem && x.CanonicalName == direct.CanonicalName)
            .OrderBy(x => x.FileOrdinal).ThenBy(x => x.RequirementOrdinal).Take(DeclarationLimit).ToArrayAsync(cancellationToken);
        return [.. requirements.Select(x => Declaration(manifests[x.FileOrdinal], x, via)).OrderBy(x => x.Path, StringComparer.Ordinal)];
    }

    private static SecurityDeclaration Declaration(string path, DependencyRequirement x, bool introducesTransitive) => new()
    {
        Path = path,
        Name = x.Name,
        Constraint = x.Constraint,
        IntroducesTransitive = introducesTransitive,
        Specification = DependencyReads.Specification(x),
    };
}

/// <summary>
/// The advisory directory. A trimmed query equal to a member token, ignoring case, lists only that token's group; any other
/// query matches member tokens by prefix, ignoring case, or titles by substring. Groups are listed newest first with their
/// affected repository count among visible repositories and, under a package filter, the package's entries in active members.
/// Under a package filter, affected repositories and AffectedOnly count only that package's findings.
/// </summary>
public sealed class ListSecurityAdvisoriesHandler(CorfedoDbContext db, IApplicationAccess access)
    : IOperationHandler<ListSecurityAdvisoriesRequest, ListSecurityAdvisoriesResponse>
{
    public async ValueTask<ListSecurityAdvisoriesResponse> Handle(ListSecurityAdvisoriesRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var visible = await SecurityReadModel.VisibleAsync(access, db, cancellationToken);
        long[] ids = [.. visible.Keys];
        var groups = db.AdvisoryGroups.AsNoTracking().Where(x => x.State == AdvisoryGroupState.Active);
        if (request.Severities.Count > 0)
        {
            AdvisorySeverity[] severities = [.. request.Severities.Select(x => (AdvisorySeverity)x)];
            groups = groups.Where(x => severities.Contains(x.Severity));
        }

        if (request.Query is { } raw)
        {
            // Tokens compare as upper("Token") COLLATE "C", the expression of their index. A prefix is a range rather than LIKE so
            // prepared (generic) plans keep the index bounds; U+10FFFF sorts after every continuation of the prefix.
            var query = raw.Trim();
            string key = query.ToUpperInvariant(), end = key + "\U0010FFFF";
            long[] exact = await db.AdvisoryGroupMembers.AsNoTracking().Where(m => EF.Functions.Collate(m.Token.ToUpper(), "C") == key)
                .Select(m => m.GroupId).ToArrayAsync(cancellationToken);
            if (exact.Length > 0) groups = groups.Where(g => exact.Contains(g.GroupId));
            else
            {
                var contains = "%" + query.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal)
                    .Replace("_", "\\_", StringComparison.Ordinal) + "%";
                var byToken = db.AdvisoryGroupMembers.Where(m => string.Compare(EF.Functions.Collate(m.Token.ToUpper(), "C"), key) >= 0
                    && string.Compare(EF.Functions.Collate(m.Token.ToUpper(), "C"), end) < 0).Select(m => m.GroupId);
                var byTitle = from r in db.AdvisoryRecords
                              where r.Summary != null && EF.Functions.ILike(r.Summary, contains, "\\")
                              join m in db.AdvisoryGroupMembers on r.OsvId equals m.Token
                              select m.GroupId;
                var matched = byToken.Union(byTitle);
                groups = groups.Where(g => matched.Contains(g.GroupId));
            }
        }

        var canonical = request.Package is { } written
            ? PackageEcosystems.CanonicalName((DependencyEcosystem)request.Ecosystem!.Value, written) : null;
        if (canonical is { } package)
        {
            var ecosystem = (DependencyEcosystem)request.Ecosystem!.Value;
            var byPackage = from a in db.AdvisoryAffected
                            where a.Ecosystem == ecosystem && a.CanonicalName == package
                            join m in db.AdvisoryGroupMembers on a.OsvId equals m.Token
                            select m.GroupId;
            groups = groups.Where(g => byPackage.Contains(g.GroupId));
        }

        var unresolved = db.VulnerabilityFindings.Where(x => ids.Contains(x.RepositoryId) && x.Detection != VulnerabilityDetection.Resolved);
        if (canonical is { } filtered)
        {
            var ecosystem = (DependencyEcosystem)request.Ecosystem!.Value;
            unresolved = unresolved.Where(x => x.Ecosystem == ecosystem && x.CanonicalName == filtered);
        }

        if (request.AffectedOnly) groups = groups.Where(g => unresolved.Any(f => f.GroupId == g.GroupId));
        var (total, capped) = await SecurityReadModel.TotalAsync(groups, cancellationToken);
        // The cursor binds the filters, so a page never continues a listing with other filters.
        var scope = string.Join('\n', request.Query, string.Join(',', request.Severities.Distinct().Order()), request.AffectedOnly, request.Ecosystem,
            request.Package);
        if (KeysetPosition<long>.ReadUnkeyed(request.Cursor, "security-advisories", scope) is { } after)
        {
            groups = groups.Where(x => x.GroupId < after.Id);
        }

        var rows = await groups.OrderByDescending(x => x.GroupId).Select(x => x.GroupId).Take(request.Limit + 1).ToArrayAsync(cancellationToken);
        long[] page = [.. rows.Take(request.Limit)];

        var headings = await SecurityReadModel.HeadingsAsync(db, page, cancellationToken);
        var tokens = (await db.AdvisoryGroupMembers.AsNoTracking().Where(x => page.Contains(x.GroupId)).ToArrayAsync(cancellationToken))
            .ToLookup(x => x.GroupId, x => x.Token);
        var dates = await (from m in db.AdvisoryGroupMembers join r in db.AdvisoryRecords on m.Token equals r.OsvId
                           where page.Contains(m.GroupId)
                           group r by m.GroupId into g
                           select new { GroupId = g.Key, Published = g.Min(x => x.Published), Modified = (DateTimeOffset?)g.Max(x => x.Modified) })
            .ToDictionaryAsync(x => x.GroupId, cancellationToken);
        var affected = await unresolved.Where(x => page.Contains(x.GroupId)).GroupBy(x => x.GroupId)
            .Select(g => new { GroupId = g.Key, Repositories = g.Select(x => x.RepositoryId).Distinct().LongCount() })
            .ToDictionaryAsync(x => x.GroupId, x => x.Repositories, cancellationToken);
        var packageEntries = new Dictionary<long, SecurityAffectedPackage[]>();
        if (canonical is { } name)
        {
            var ecosystem = (DependencyEcosystem)request.Ecosystem!.Value;
            var entries = await (from a in db.AdvisoryAffected
                                 join m in db.AdvisoryGroupMembers on a.OsvId equals m.Token
                                 join r in db.AdvisoryRecords on a.OsvId equals r.OsvId
                                 where page.Contains(m.GroupId) && a.Ecosystem == ecosystem && a.CanonicalName == name
                                     && r.Withdrawn == null && r.UnlistedAt == null
                                 orderby a.OsvId, a.AffectedOrdinal
                                 select new { m.GroupId, Entry = a, r.Source }).AsNoTracking().ToArrayAsync(cancellationToken);
            var packages = await SecurityReadModel.AffectedPackagesAsync(db, [.. entries.Select(x => (x.Entry, x.Source))], cancellationToken);
            packageEntries = entries.Zip(packages).GroupBy(x => x.First.GroupId).ToDictionary(g => g.Key, g => g.Select(x => x.Second).ToArray());
        }

        return new()
        {
            Advisories = [.. page.Select(id => new SecurityAdvisoryRow
            {
                Advisory = headings[id],
                Aliases = [.. tokens[id].Where(x => x != headings[id].AdvisoryId).Order(StringComparer.Ordinal)],
                Published = dates.GetValueOrDefault(id)?.Published,
                Modified = dates.GetValueOrDefault(id)?.Modified,
                AffectedRepositories = affected.GetValueOrDefault(id),
                PackageEntries = packageEntries.GetValueOrDefault(id) ?? [],
            })],
            NextCursor = rows.Length > request.Limit ? KeysetPosition<long>.WriteUnkeyed(page[^1], "security-advisories", scope) : null,
            Total = total,
            TotalCapped = capped,
        };
    }
}

/// <summary>
/// One advisory group by any member token or display ID. Content of every member is returned with its attribution;
/// affected packages come from active members; the workspace section lists unresolved findings in visible repositories.
/// </summary>
public sealed class GetSecurityAdvisoryHandler(CorfedoDbContext db, IApplicationAccess access, ICurrentActor actor)
    : IOperationHandler<GetSecurityAdvisoryRequest, GetSecurityAdvisoryResponse>
{
    private const int WorkspaceFindings = 1000;

    public async ValueTask<GetSecurityAdvisoryResponse> Handle(GetSecurityAdvisoryRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var visible = await SecurityReadModel.VisibleAsync(access, db, cancellationToken);
        var groupId = await SecurityReadModel.ResolveGroupAsync(db, request.Advisory, cancellationToken)
            ?? throw new OperationFailure(FailureCode.NotFound, "The advisory does not exist.");
        var group = await db.AdvisoryGroups.AsNoTracking().SingleAsync(x => x.GroupId == groupId, cancellationToken);
        var heading = (await SecurityReadModel.HeadingsAsync(db, [groupId], cancellationToken))[groupId];
        string[] tokens = [.. (await db.AdvisoryGroupMembers.AsNoTracking().Where(x => x.GroupId == groupId).Select(x => x.Token)
            .ToArrayAsync(cancellationToken)).Order(StringComparer.Ordinal)];
        var records = await db.AdvisoryRecords.AsNoTracking().Where(x => tokens.Contains(x.OsvId)).OrderBy(x => x.OsvId).ToArrayAsync(cancellationToken);
        string[] ids = [.. records.Select(x => x.OsvId)];
        var cwes = (await db.AdvisoryCwes.AsNoTracking().Where(x => ids.Contains(x.OsvId)).ToArrayAsync(cancellationToken))
            .ToLookup(x => x.OsvId, x => x.CweId);
        var vectors = (await db.AdvisorySeverities.AsNoTracking().Where(x => ids.Contains(x.OsvId) && x.AffectedOrdinal == null)
            .OrderBy(x => x.SeverityOrdinal).ToArrayAsync(cancellationToken)).ToLookup(x => x.OsvId);
        var references = (await db.AdvisoryReferences.AsNoTracking().Where(x => ids.Contains(x.OsvId)).OrderBy(x => x.ReferenceOrdinal)
            .ToArrayAsync(cancellationToken)).ToLookup(x => x.OsvId);
        string[] active = [.. records.Where(x => x.Withdrawn == null && x.UnlistedAt == null).Select(x => x.OsvId)];
        var affected = await db.AdvisoryAffected.AsNoTracking().Where(x => active.Contains(x.OsvId)).OrderBy(x => x.OsvId).ThenBy(x => x.AffectedOrdinal)
            .ToArrayAsync(cancellationToken);
        var packages = await SecurityReadModel.AffectedPackagesAsync(db,
            [.. affected.Select(x => (x, records.First(r => r.OsvId == x.OsvId).Source))], cancellationToken);
        var severityRecord = records.FirstOrDefault(x => x.OsvId == group.SeverityOsvId);

        long[] repositories = [.. visible.Keys];
        long[] groups = [groupId, .. await db.AdvisoryGroups.AsNoTracking().Where(x => x.MergedIntoGroupId == groupId).Select(x => x.GroupId)
            .ToArrayAsync(cancellationToken)];
        var findings = await db.VulnerabilityFindings.AsNoTracking()
            .Where(x => repositories.Contains(x.RepositoryId) && groups.Contains(x.GroupId) && x.Detection != VulnerabilityDetection.Resolved)
            .OrderBy(x => x.RepositoryId).ThenBy(x => x.FindingId).Take(WorkspaceFindings + 1).ToArrayAsync(cancellationToken);
        var rows = await SecurityReadModel.RowsAsync(db, [.. findings.Take(WorkspaceFindings)], visible, cancellationToken);
        string[] named = [.. cwes.SelectMany(x => x).Distinct(StringComparer.Ordinal)];
        var entries = await db.WeaknessEntries.AsNoTracking().Where(x => named.Contains(x.CweId))
            .ToDictionaryAsync(x => x.CweId, StringComparer.Ordinal, cancellationToken);
        var catalogue = await db.WeaknessCatalogues.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Source == WeaknessSync.Source && x.Version != null, cancellationToken);

        return new()
        {
            Coverage = SecurityReadModel.Coverage(await SecurityReadModel.StatesAsync(db, actor.TenantId, visible.Keys, cancellationToken)),
            Weaknesses = [.. named.OrderBy(x => x.Length).ThenBy(x => x, StringComparer.Ordinal).Select(x => new SecurityWeakness
            {
                CweId = x,
                Name = entries.GetValueOrDefault(x)?.Name,
                Summary = entries.GetValueOrDefault(x)?.Summary,
            })],
            WeaknessCatalogue = catalogue is { Version: { } version, ReleaseDate: { } released }
                ? new() { Version = version, Released = new DateTimeOffset(released.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) }
                : null,
            Advisory = heading,
            Aliases = [.. tokens.Where(x => x != group.DisplayId)],
            Members = [.. records.Select(x => new SecurityAdvisoryMember
            {
                Source = SecurityReadModel.Attribution(x.OsvId, x.Source),
                Summary = x.Summary,
                Details = x.Details,
                Published = x.Published,
                Modified = x.Modified,
                Withdrawn = x.Withdrawn,
                Active = x.Withdrawn == null && x.UnlistedAt == null,
                Severity = (SecuritySeverity)x.Severity,
                Cwes = [.. cwes[x.OsvId].Order(StringComparer.Ordinal)],
                References = [.. references[x.OsvId].Select(r => new SecurityAdvisoryReference { Type = r.Type.ToString(), Url = r.Url })],
                Vectors = [.. vectors[x.OsvId].Select(v => new SecuritySeverityVector { Type = VectorType(v), Score = v.Score })],
            })],
            CvssV3Score = group.CvssV3Score,
            CvssV3Vector = severityRecord?.CvssV3Vector,
            PublisherSeverity = group.DatabaseSeverity is { } label && group.CvssRating is { } rating && (int)rating != (int)label
                ? (SecuritySeverity)label
                : null,
            AffectedPackages = packages,
            AffectedInWorkspace = [.. rows.GroupBy(x => x.RepositoryId).Select(g => new SecurityRepositoryFindings
            {
                RepositoryId = g.Key,
                Name = visible[g.Key],
                Findings = [.. g],
            })],
            AffectedTruncated = findings.Length > WorkspaceFindings,
        };
    }

    private static string VectorType(AdvisorySeverityEntry entry) => entry.Type switch
    {
        AdvisorySeverityType.CvssV2 => "CVSS_V2",
        AdvisorySeverityType.CvssV3 => "CVSS_V3",
        AdvisorySeverityType.CvssV4 => "CVSS_V4",
        AdvisorySeverityType.Ubuntu => "Ubuntu",
        _ => entry.TypeText ?? "Other",
    };
}

/// <summary>
/// Findings of one package per subject (version, constraint or ref) and state, among visible repositories, with the
/// advisories of each subject's unresolved findings and the fixed versions their matched entries state, each concrete
/// version's upgrade candidate, and the package's advisories over all subjects.
/// </summary>
public sealed class GetPackageFindingsHandler(CorfedoDbContext db, IApplicationAccess access)
    : IOperationHandler<GetPackageFindingsRequest, GetPackageFindingsResponse>
{
    public async ValueTask<GetPackageFindingsResponse> Handle(GetPackageFindingsRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var visible = await SecurityReadModel.VisibleAsync(access, db, cancellationToken);
        long[] ids = [.. visible.Keys];
        var ecosystem = (DependencyEcosystem)request.Ecosystem;
        var findings = await db.VulnerabilityFindings.AsNoTracking()
            .Where(x => ids.Contains(x.RepositoryId) && x.Ecosystem == ecosystem && x.CanonicalName == request.Name).ToArrayAsync(cancellationToken);
        var unresolved = findings.Where(x => x.Detection != VulnerabilityDetection.Resolved).ToArray();
        var headings = await SecurityReadModel.HeadingsAsync(db, unresolved.Select(x => x.GroupId), cancellationToken);
        var fixes = await SecurityReadModel.FixedVersionsAsync(db, [.. unresolved.Select(x => x.FindingId)], cancellationToken);
        // Upgrade candidates belong to a concrete version, installed or declared, as on the overview.
        var (candidates, pending) = await UpgradeCandidates.EvaluateAsync(db,
            SecurityReadModel.Open(db.VulnerabilityFindings.AsNoTracking()
                .Where(x => ids.Contains(x.RepositoryId) && x.Ecosystem == ecosystem && x.CanonicalName == request.Name)),
            cancellationToken);
        var upgrades = candidates.ToDictionary(x => x.Row.Version, x => x.Row, StringComparer.Ordinal);
        var waiting = pending.Select(x => x.Version).ToHashSet(StringComparer.Ordinal);
        static bool Concrete(VulnerabilityOrigin origin) => origin is VulnerabilityOrigin.Installed or VulnerabilityOrigin.Declared;
        var versions = findings.GroupBy(x => (x.Origin, x.Subject)).Select(g => new SecurityPackageVersionFindings
        {
            Origin = (SecurityFindingOrigin)g.Key.Origin,
            Subject = g.Key.Subject,
            Open = g.LongCount(x => SecurityReadModel.State(x) == SecurityFindingState.Open),
            Uncertain = g.LongCount(x => SecurityReadModel.State(x) == SecurityFindingState.Uncertain),
            Dismissed = g.LongCount(x => SecurityReadModel.State(x) == SecurityFindingState.Dismissed),
            Resolved = g.LongCount(x => SecurityReadModel.State(x) == SecurityFindingState.Resolved),
            Repositories = g.Select(x => x.RepositoryId).Distinct().LongCount(),
            Advisories = [.. g.Where(x => x.Detection != VulnerabilityDetection.Resolved).GroupBy(x => x.GroupId)
                .OrderByDescending(a => a.Max(x => x.SeverityRank)).ThenBy(a => headings[a.Key].AdvisoryId, StringComparer.Ordinal)
                .Select(a => new SecurityPackageAdvisory
                {
                    Advisory = headings[a.Key],
                    FixedVersions = [.. a.SelectMany(x => fixes.GetValueOrDefault(x.FindingId, [])).Distinct().Order(StringComparer.Ordinal)],
                    Open = a.LongCount(x => SecurityReadModel.State(x) == SecurityFindingState.Open),
                    Uncertain = a.LongCount(x => SecurityReadModel.State(x) == SecurityFindingState.Uncertain),
                    Dismissed = a.LongCount(x => SecurityReadModel.State(x) == SecurityFindingState.Dismissed),
                })],
            Upgrade = Concrete(g.Key.Origin) && upgrades.TryGetValue(g.Key.Subject, out var upgrade)
                ? new()
                {
                    Candidate = upgrade.Candidate,
                    AddressedFindings = upgrade.AddressedFindings,
                    OpenFindings = upgrade.OpenFindings,
                    RemainingAdvisories = upgrade.RemainingAdvisories,
                }
                : null,
            UpgradePending = Concrete(g.Key.Origin) && waiting.Contains(g.Key.Subject),
        });
        var advisories = unresolved.GroupBy(x => x.GroupId)
            .Select(a => new { Findings = a, Rank = a.Max(x => x.SeverityRank), Repositories = a.Select(x => x.RepositoryId).Distinct().LongCount() })
            .OrderByDescending(a => a.Rank).ThenByDescending(a => a.Repositories).ThenBy(a => headings[a.Findings.Key].AdvisoryId, StringComparer.Ordinal)
            .Select(a => new SecurityPackageAffectingAdvisory
            {
                Advisory = headings[a.Findings.Key],
                Versions = [.. a.Findings.Select(x => (x.Origin, x.Subject)).Distinct().OrderBy(x => x.Origin).ThenBy(x => x.Subject, StringComparer.Ordinal)
                    .Select(x => new SecurityPackageVersionKey { Origin = (SecurityFindingOrigin)x.Origin, Subject = x.Subject })],
                Repositories = a.Repositories,
                Open = a.Findings.LongCount(x => SecurityReadModel.State(x) == SecurityFindingState.Open),
                Uncertain = a.Findings.LongCount(x => SecurityReadModel.State(x) == SecurityFindingState.Uncertain),
                Dismissed = a.Findings.LongCount(x => SecurityReadModel.State(x) == SecurityFindingState.Dismissed),
            });
        return new()
        {
            Versions = [.. versions.OrderBy(x => x.Origin).ThenBy(x => x.Subject, StringComparer.Ordinal)],
            Advisories = [.. advisories],
        };
    }
}
