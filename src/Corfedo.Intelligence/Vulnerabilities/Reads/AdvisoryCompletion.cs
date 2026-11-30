using System.Data;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Dependencies;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Vulnerabilities;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Intelligence.Dependencies;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Intelligence.Vulnerabilities.Reads;

/// <summary>
/// Advisory ID completion. With a prefix, over all active groups: an exact member token first, then member tokens under the
/// prefix read from the token index in batches, one suggestion per group, until limit + 1 groups or the end of the range.
/// Tokens compare as <c>upper("Token") COLLATE "C"</c>, the expression of their index. Without a prefix, the active groups
/// with open findings in the current repositories the purpose admits, most affected repositories first.
/// </summary>
public sealed class CompleteSecurityAdvisoriesHandler(CorfedoDbContext db, IApplicationAccess access, ICurrentActor actor)
    : IOperationHandler<CompleteSecurityAdvisoriesRequest, CompleteSecurityAdvisoriesResponse>
{
    private const int Batch = 50;

    private sealed record TokenRow
    {
        public long GroupId { get; init; }
        public string Token { get; init; } = "";
        public string Key { get; init; } = "";
    }

    // The repositories the purpose admits, split by whether their evaluation is current.
    private sealed record MarkerScope
    {
        public required long[] Current { get; init; }
        public required IReadOnlyList<RepositorySecurityStateCount> NotCurrent { get; init; }
    }

    public ValueTask<CompleteSecurityAdvisoriesResponse> Handle(CompleteSecurityAdvisoriesRequest request, CancellationToken cancellationToken) =>
        DependencyDeadline.RunAsync(DependencyDeadline.Completion, cancellationToken, async ct =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
            var scope = await ScopeAsync(request.Purpose, ct);
            var (page, hasMore) = request.Prefix is { } prefix ? await MatchingAsync(prefix, request.Limit, ct)
                : scope is null ? ([], false) : await AffectingAsync(scope, request.Limit, ct);
            var headings = await SecurityReadModel.HeadingsAsync(db, page.Select(x => x.GroupId), ct);
            var markers = scope is null ? null : await MarkersAsync(scope, [.. page.Select(x => x.GroupId)], ct);
            return new CompleteSecurityAdvisoriesResponse
            {
                HasMore = hasMore, NotCurrent = scope?.NotCurrent ?? [],
                Suggestions = [.. page.Select(x => new SecurityAdvisorySuggestion
                {
                    DisplayId = headings[x.GroupId].AdvisoryId, MatchedToken = x.Token is null || x.Token == headings[x.GroupId].AdvisoryId ? null : x.Token,
                    Title = headings[x.GroupId].Title, Marker = markers?[x.GroupId]
                })]
            };
        });

    private async Task<((long GroupId, string? Token)[] Page, bool HasMore)> MatchingAsync(string prefix, int limit, CancellationToken ct)
    {
        string key = prefix.ToUpperInvariant(), end = key + "\U0010FFFF";
        const short active = (short)AdvisoryGroupState.Active;
        var exact = await db.Database.SqlQuery<TokenRow>($"""
            SELECT m."GroupId", m."Token", upper(m."Token") COLLATE "C" AS "Key" FROM intelligence.advisory_group_members m
            JOIN intelligence.advisory_groups g ON g."GroupId" = m."GroupId" AND g."State" = {active}
            WHERE upper(m."Token") COLLATE "C" = {key} ORDER BY m."Token" COLLATE "C"
            """).ToArrayAsync(ct);
        var chosen = new List<TokenRow>();
        var groups = new HashSet<long>();
        foreach (var row in exact) if (groups.Add(row.GroupId)) chosen.Add(row);
        var (lastKey, lastToken) = (key, (string?)null);
        while (chosen.Count <= limit)
        {
            var rows = await db.Database.SqlQuery<TokenRow>($"""
                SELECT m."GroupId", m."Token", upper(m."Token") COLLATE "C" AS "Key" FROM intelligence.advisory_group_members m
                JOIN intelligence.advisory_groups g ON g."GroupId" = m."GroupId" AND g."State" = {active}
                WHERE upper(m."Token") COLLATE "C" >= {lastKey} AND upper(m."Token") COLLATE "C" < {end}
                    AND ({lastToken}::text IS NULL OR upper(m."Token") COLLATE "C" > {lastKey} OR m."Token" COLLATE "C" > {lastToken})
                ORDER BY upper(m."Token") COLLATE "C", m."Token" COLLATE "C"
                LIMIT {Batch}
                """).ToArrayAsync(ct);
            foreach (var row in rows)
                if (groups.Add(row.GroupId) && chosen.Count <= limit) chosen.Add(row);
            if (rows.Length < Batch) break;
            (lastKey, lastToken) = (rows[^1].Key, rows[^1].Token);
        }
        return ([.. chosen.Take(limit).Select(x => (x.GroupId, (string?)x.Token))], chosen.Count > limit);
    }

    // Open findings of a merged group count for the group it was merged into.
    private async Task<((long GroupId, string? Token)[] Page, bool HasMore)> AffectingAsync(MarkerScope scope, int limit, CancellationToken ct)
    {
        long[] current = scope.Current;
        var rows = await (from f in SecurityReadModel.Open(db.VulnerabilityFindings.AsNoTracking()).Where(x => current.Contains(x.RepositoryId))
                          join g in db.AdvisoryGroups.AsNoTracking() on f.GroupId equals g.GroupId
                          join a in db.AdvisoryGroups.AsNoTracking() on g.MergedIntoGroupId ?? g.GroupId equals a.GroupId
                          where a.State == AdvisoryGroupState.Active
                          group f.RepositoryId by new { a.GroupId, a.DisplayId } into x
                          select new { x.Key.GroupId, x.Key.DisplayId, Repositories = x.Distinct().Count() })
            .OrderByDescending(x => x.Repositories).ThenBy(x => EF.Functions.Collate(x.DisplayId, "C")).Take(limit + 1).ToArrayAsync(ct);
        return ([.. rows.Take(limit).Select(x => (x.GroupId, (string?)null))], rows.Length > limit);
    }

    // SecurityRead, and CodeRead for the SearchScope purpose. A repository is current when its state comes from an evaluation of the
    // serving build. Null without such a repository.
    private async Task<MarkerScope?> ScopeAsync(CompletionPurpose purpose, CancellationToken ct)
    {
        var required = purpose == CompletionPurpose.SearchScope ? RepositoryPermissions.SecurityRead | RepositoryPermissions.CodeRead : RepositoryPermissions.SecurityRead;
        long[] repositories = await access.Repositories(required).Select(x => x.RepositoryId).ToArrayAsync(ct);
        if (repositories.Length == 0) return null;
        var states = await SecurityReadModel.StatesAsync(db, actor.TenantId, repositories, ct);
        long[] current = [.. repositories.Where(x => SecurityReadModel.Current(states.GetValueOrDefault(x)))];
        var notCurrent = repositories.Where(x => !current.Contains(x)).GroupBy(x => states.TryGetValue(x, out var s) ? s : RepositorySecurityState.NotIndexed)
            .OrderBy(g => g.Key).Select(g => new RepositorySecurityStateCount { State = g.Key, Repositories = g.LongCount() }).ToArray();
        return new MarkerScope { Current = current, NotCurrent = notCurrent };
    }

    // Yes with an open finding of the group (or a group merged into it) in a current repository; otherwise No when every
    // repository in scope is current and Unknown when some is not.
    private async Task<Dictionary<long, SecurityAdvisoryMarker>> MarkersAsync(MarkerScope scope, long[] groups, CancellationToken ct)
    {
        long[] current = scope.Current;
        var merged = await db.AdvisoryGroups.AsNoTracking().Where(x => x.MergedIntoGroupId != null && groups.Contains(x.MergedIntoGroupId.Value))
            .Select(x => new { x.GroupId, Into = x.MergedIntoGroupId!.Value }).ToArrayAsync(ct);
        var owner = merged.ToDictionary(x => x.GroupId, x => x.Into);
        foreach (var group in groups) owner[group] = group;
        long[] all = [.. owner.Keys];
        var open = (await SecurityReadModel.Open(db.VulnerabilityFindings.AsNoTracking()).Where(x => current.Contains(x.RepositoryId) && all.Contains(x.GroupId))
            .Select(x => x.GroupId).Distinct().ToArrayAsync(ct)).Select(x => owner[x]).ToHashSet();
        return groups.ToDictionary(x => x, x => open.Contains(x) ? SecurityAdvisoryMarker.Yes
            : scope.NotCurrent.Count > 0 ? SecurityAdvisoryMarker.Unknown : SecurityAdvisoryMarker.No);
    }
}
