using System.Text.Json;
using Corfedo.Contracts.Ai;
using Corfedo.Contracts.Authorization;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Ai;
using Corfedo.Data.Entities.Audit;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Authorization;
using Corfedo.Runtime.Execution;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Ai.Traces;

/// <summary>A run as the access check needs it: its effective actor, its conversation's owner and the authority it stored at start.</summary>
public sealed record TracedRun
{
    public required Guid RunId { get; init; }
    public required Guid ActorId { get; init; }
    public required Guid ConversationOwner { get; init; }
    public required AgentRunAuthority Authority { get; init; }
}

/// <summary>
/// The caller's levels on one run. <see cref="Audited"/> are the levels of another actor's run that the Every run path discloses;
/// <see cref="ContentNeedsRepositories"/> is set when that path would give Content but the caller cannot read every repository the run
/// could read.
/// </summary>
public readonly record struct TraceAccess
{
    public required AgentTraceLevels Levels { get; init; }
    public required AgentTraceLevels Audited { get; init; }
    public required bool ContentNeedsRepositories { get; init; }
}

/// <summary>
/// The one access check of agent traces: which levels the caller may see on a run through the path of the scope it is read in. The Own
/// scope applies the Own runs row to the caller's own runs; the All scope applies the Every run row to every run, the caller's own included.
/// Settings, the installation ceiling and repository access are evaluated on every request, so a lowered setting applies on the next read.
/// </summary>
public sealed class AgentTraceAccess(CorfedoDbContext db, OperationAccess operation, IApplicationAccess access, AgentTraceOptions ceiling, AuditLog audit,
    AuditSource source, TimeProvider time)
{
    /// <summary>Content and System prompt of another actor's run are audited once per caller, run and level within this window.</summary>
    public static readonly TimeSpan AuditWindow = TimeSpan.FromHours(1);

    private AgentTraceScopes? _scopes;

    public Guid Viewer => operation.Tenant.ActorId;

    public async Task<AgentTraceScopes> ScopesAsync(CancellationToken cancellationToken)
    {
        if (_scopes is { } known) return known;
        var tenant = operation.Tenant;
        var (own, every, _) = await TraceLevels.ReadAsync(db, tenant.TenantId, cancellationToken);
        _scopes = AgentTraceScopes.Of(tenant.Permissions, own, every, ceiling);
        return _scopes.Value;
    }

    /// <summary>The caller's levels on each run in the scope; repository access is read once for all of them.</summary>
    public async Task<IReadOnlyDictionary<Guid, TraceAccess>> LevelsAsync(IReadOnlyCollection<TracedRun> runs, AiTraceScope scope,
        CancellationToken cancellationToken)
    {
        var scopes = await ScopesAsync(cancellationToken);
        var viewer = Viewer;
        var result = new Dictionary<Guid, TraceAccess>();
        if (scope == AiTraceScope.Own)
        {
            foreach (var run in runs)
                result[run.RunId] = new() { Levels = Own(run, scopes, viewer), Audited = AgentTraceLevels.None, ContentNeedsRepositories = false };
            return result;
        }
        // Content on the Every run path needs read access to every repository the run could read.
        var checks = (scopes.EveryRun & AgentTraceLevels.Content) != 0 ? runs.ToList() : [];
        bool? everyRepository = null;
        HashSet<long> active = [], readable = [];
        long[] named = [.. checks.Where(x => !x.Authority.AllRepositories).SelectMany(x => x.Authority.RepositoryIds).Distinct()];
        if (checks.Any(x => x.Authority.AllRepositories))
            everyRepository = await ProductAccessQueries.ActiveRepositories(db, operation.Tenant.TenantId).CountAsync(cancellationToken)
                == await access.Repositories(RepositoryPermissions.CodeRead).CountAsync(cancellationToken);
        if (named.Length > 0)
        {
            active = [.. await ProductAccessQueries.ActiveRepositories(db, operation.Tenant.TenantId).Where(x => named.Contains(x.RepositoryId))
                .Select(x => x.RepositoryId).ToListAsync(cancellationToken)];
            readable = [.. await access.Repositories(RepositoryPermissions.CodeRead).Where(x => named.Contains(x.RepositoryId))
                .Select(x => x.RepositoryId).ToListAsync(cancellationToken)];
        }
        foreach (var run in runs)
        {
            var every = scopes.EveryRun;
            var needs = false;
            if (checks.Contains(run))
            {
                // A repository deleted since the run started can be read by nobody; only repositories that still exist are required.
                var allowed = run.Authority.AllRepositories ? everyRepository!.Value
                    : run.Authority.RepositoryIds.Where(active.Contains).All(readable.Contains);
                if (!allowed) { every &= ~AgentTraceLevels.Content; needs = true; }
            }
            var levels = AgentTraceScopes.Normalize(every);
            var audited = run.ActorId == viewer ? AgentTraceLevels.None : levels & (AgentTraceLevels.Content | AgentTraceLevels.SystemPrompt);
            result[run.RunId] = new() { Levels = levels, Audited = audited, ContentNeedsRepositories = needs };
        }
        return result;
    }

    public async Task<TraceAccess> LevelsAsync(TracedRun run, AiTraceScope scope, CancellationToken cancellationToken) =>
        (await LevelsAsync([run], scope, cancellationToken))[run.RunId];

    /// <summary>
    /// Records the disclosure of <paramref name="disclosed"/> levels of each run as <c>agent_trace.content_viewed</c>, leaving out levels
    /// already recorded for the caller and run within the window. The caller's lock per run serializes concurrent reads.
    /// </summary>
    public async Task AuditAsync(IReadOnlyCollection<(TracedRun Run, AgentTraceLevels Disclosed)> disclosures, string? node, CancellationToken cancellationToken)
    {
        var pending = disclosures.Where(x => x.Disclosed != AgentTraceLevels.None).ToList();
        if (pending.Count == 0) return;
        var viewer = Viewer;
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        foreach (var run in pending.Select(x => x.Run.RunId).Order())
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({"agent_trace.content_viewed:" + viewer.ToString("D") + ":" + run.ToString("D")}, 0))",
                cancellationToken);
        var keys = pending.Select(x => x.Run.RunId.ToString("D")).ToArray();
        var since = now - AuditWindow;
        var recorded = await (from entry in db.AuditEvents.AsNoTracking()
                              join reference in db.AuditEventReferences.AsNoTracking() on entry.AuditEventId equals reference.AuditEventId
                              where reference.Kind == AuditObjectKind.Run && reference.Role == AuditReferenceRole.Subject && keys.Contains(reference.Key)
                                  && reference.CreatedAt >= since && entry.Action == AuditActions.AgentTraceContentViewed.Name && entry.ActorId == viewer
                              select new { reference.Key, entry.Detail }).ToListAsync(cancellationToken);
        var seen = recorded.GroupBy(x => x.Key).ToDictionary(x => x.Key, x => x.Aggregate(AgentTraceLevels.None, (held, y) => held | Parse(y.Detail)));
        foreach (var (run, disclosed) in pending)
        {
            var levels = disclosed & ~seen.GetValueOrDefault(run.RunId.ToString("D"));
            if (levels == AgentTraceLevels.None) continue;
            audit.Append(db, source, AuditActions.AgentTraceContentViewed.For(AuditRef.Run(run.RunId), new() { Levels = Names(levels), Node = node })
                .With(AuditReferenceRole.Owner, AuditRef.Actor(run.ActorId)).WithTime(now));
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static AgentTraceLevels Own(TracedRun run, AgentTraceScopes scopes, Guid viewer) =>
        run.ActorId == viewer && run.ConversationOwner == viewer ? scopes.OwnRuns : AgentTraceLevels.None;

    private static readonly (AgentTraceLevels Level, string Name)[] AuditedLevels =
        [(AgentTraceLevels.Content, "content"), (AgentTraceLevels.SystemPrompt, "system_prompt")];

    private static string[] Names(AgentTraceLevels levels) => [.. AuditedLevels.Where(x => (levels & x.Level) != 0).Select(x => x.Name)];

    private static AgentTraceLevels Parse(string? detail)
    {
        if (detail is null) return AgentTraceLevels.None;
        var names = JsonDocument.Parse(detail).RootElement.GetProperty("levels").EnumerateArray().Select(x => x.GetString()).ToHashSet();
        return AuditedLevels.Where(x => names.Contains(x.Name)).Aggregate(AgentTraceLevels.None, (held, x) => held | x.Level);
    }
}
