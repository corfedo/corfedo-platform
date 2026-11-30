using System.Data;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;
using Corfedo.Contracts.Search;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Intelligence;
using Corfedo.Features.Search.Query;
using Corfedo.Features.Search.Scope;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Intelligence.Vulnerabilities.Reads;

/// <summary>
/// Resolves affected_by: qualifiers to repository sets over the vulnerability evaluation of the builds search reads. A repository
/// matches when it has an open finding of the advisory's group or a group merged into it; an advisory ID no group has matches no
/// repository. Repositories the evaluation cannot decide are returned with a reason.
/// </summary>
public sealed class AdvisoryQualifierResolver(CorfedoDbContext db, IApplicationAccess access, ICurrentActor actor)
{
    /// <param name="candidates">The repositories the caller may search.</param>
    /// <param name="routed">The build search reads for a repository; null when it has none.</param>
    public async Task<IReadOnlyDictionary<CodeScopeQualifier, ProjectionQualifierMatch>> ResolveAsync(IReadOnlyList<CodeScopeQualifier> qualifiers,
        IReadOnlyList<long> candidates, Func<long, Guid?> routed, CancellationToken cancellationToken)
    {
        var advisories = qualifiers.OfType<AdvisoryScopeQualifier>().Distinct().ToArray();
        var resolved = new Dictionary<CodeScopeQualifier, ProjectionQualifierMatch>();
        if (advisories.Length == 0) return resolved;

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var visible = (await access.Repositories(RepositoryPermissions.SecurityRead | RepositoryPermissions.CodeRead).Select(x => x.RepositoryId)
            .ToArrayAsync(cancellationToken)).ToHashSet();
        long[] readable = [.. candidates.Where(visible.Contains)];
        var states = await SecurityReadModel.StatesAsync(db, actor.TenantId, readable, cancellationToken);
        var evaluated = await db.VulnerabilityProjections.AsNoTracking().Where(x => readable.Contains(x.RepositoryId))
            .ToDictionaryAsync(x => x.RepositoryId, x => x.EvaluatedBuildId, cancellationToken);
        // Findings describe a repository only when its current evaluation is of the build search reads.
        var undecided = new Dictionary<long, ScopeExclusionReason>();
        foreach (var id in candidates)
            if (!visible.Contains(id)) undecided[id] = ScopeExclusionReason.NoAccess;
            else if (!SecurityReadModel.Current(states.GetValueOrDefault(id))
                || !evaluated.TryGetValue(id, out var build) || routed(id) != build)
                undecided[id] = ScopeExclusionReason.NotAnalysed;
        long[] decided = [.. readable.Where(x => !undecided.ContainsKey(x))];

        foreach (var advisory in advisories)
        {
            long[] groups = await SecurityReadModel.GroupsOfTokenAsync(db, advisory.Identifier, cancellationToken);
            var findings = await db.VulnerabilityFindings.AsNoTracking()
                .Where(x => decided.Contains(x.RepositoryId) && groups.Contains(x.GroupId) && x.DismissalReason == null
                    && (x.Detection == VulnerabilityDetection.Affected || x.Detection == VulnerabilityDetection.Uncertain))
                .Select(x => new { x.RepositoryId, x.Detection }).Distinct().ToArrayAsync(cancellationToken);
            var matched = findings.Where(x => x.Detection == VulnerabilityDetection.Affected).Select(x => x.RepositoryId).ToHashSet();
            var reasons = new Dictionary<long, ScopeExclusionReason>(undecided);
            // An uncertain finding without an open one cannot say whether the advisory affects the repository.
            foreach (var finding in findings)
                if (!matched.Contains(finding.RepositoryId)) reasons.TryAdd(finding.RepositoryId, ScopeExclusionReason.Uncertain);
            resolved[advisory] = new() { Matched = matched, Undecided = reasons };
        }
        await transaction.CommitAsync(cancellationToken);
        return resolved;
    }
}
