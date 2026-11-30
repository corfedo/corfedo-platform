using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Features.Repositories;
using Corfedo.Features.Sources.Connections;
using Corfedo.Features.Sources.Discovery;
using Corfedo.Features.Sources.Forge;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Scheduling;
using Corfedo.Work;
using Corfedo.Runtime.Security;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Features.Indexing.Claims;
using Corfedo.Features.Indexing.Requests;

namespace Corfedo.Features.Sources.Sync;

public sealed record DispatchForgeSync;
public sealed record SynchronizeForgeScope
{
    public required string BudgetScope { get; init; }
}

/// <summary>
/// One slice of a connection's synchronization, run in the connection's tenant for the attempt of the scope job that holds the connection's
/// budget scope, in the same process; every commit is guarded by that attempt. True when a slice ran.
/// </summary>
[Operation("sources.forge_sync.slice", PlatformRole.Worker)]
public sealed record RunForgeSyncSlice : ITenantSystemOperation<bool>
{
    public required Guid TenantId { get; init; }
    public required Guid ForgeConnectionId { get; init; }
    public required string BudgetScope { get; init; }
    public required JobRun Job { get; init; }
}

/// <summary>
/// Jobs of pull synchronization. The installation dispatcher requests the job of each budget scope with runnable work; the scope job gives
/// one connection of the scope a bounded slice and requests itself while the scope has runnable work.
/// </summary>
public static class ForgeSync
{
    public const string JobKind = "forge-sync";
    public static readonly TimeSpan DispatchInterval = TimeSpan.FromSeconds(30);
    public static readonly JobDefinition<DispatchForgeSync> DispatchDefinition =
        JobDefinition.Create<DispatchForgeSync>("sources.forge-sync-dispatch");
    public static readonly JobDefinition<SynchronizeForgeScope> Definition = JobDefinition.Create<SynchronizeForgeScope>("sources.forge-sync-scope",
        policy: new() { Attempts = 5 });

    // The merge key of a scope's job: a digest of the budget scope.
    public static string ScopeKey(string budgetScope) =>
        "scope:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(budgetScope)));

    /// <summary>Requests the job of <paramref name="budgetScope"/> in the context's open transaction.</summary>
    internal static async Task RequestAsync(CorfedoDbContext db, JobOperations jobs, string budgetScope, RequestMode mode,
        CancellationToken cancellationToken) =>
        await jobs.RequestAsync(db.Database.WorkTransaction(), Definition, new() { BudgetScope = budgetScope },
            options: new() { MergeKey = ScopeKey(budgetScope), Mode = mode }, cancellationToken: cancellationToken);

    // Connections that may run a slice at @now: enabled, of an active tenant (@active), not waiting after a transient failure, in a
    // scope without a hard throttle, with an active run whose rate-limit wait has passed or a due schedule (discovery only with an
    // enabled rule). Crosses tenants; callers add scope predicates.
    internal const string RunnableSql = """
        FROM catalog.forge_connections c
        JOIN identity.tenants t ON t."TenantId" = c."TenantId"
        WHERE t."State" = @active AND c."Enabled" AND (c."SyncNotBefore" IS NULL OR c."SyncNotBefore" <= @now)
            AND NOT EXISTS (SELECT 1 FROM catalog.forge_throttles f WHERE f."BudgetScope" = c."BudgetScope" AND f."BlockedUntil" > @now)
            AND (EXISTS (SELECT 1 FROM catalog.change_check_runs r WHERE r."TenantId" = c."TenantId" AND r."ForgeConnectionId" = c."ForgeConnectionId"
                    AND r."State" = 0 AND (r."NotBefore" IS NULL OR r."NotBefore" <= @now))
                OR EXISTS (SELECT 1 FROM catalog.discovery_runs r JOIN catalog.discovery_rules u ON u."TenantId" = r."TenantId" AND u."RuleId" = r."RuleId"
                    WHERE u."TenantId" = c."TenantId" AND u."ForgeConnectionId" = c."ForgeConnectionId" AND r."State" = 0
                        AND (r."NotBefore" IS NULL OR r."NotBefore" <= @now))
                OR c."ChangeCheckMinutes" IS NOT NULL
                    AND (c."ScheduledCheckAt" IS NULL OR c."ScheduledCheckAt" + make_interval(mins => c."ChangeCheckMinutes") <= @now)
                OR c."DiscoveryMinutes" IS NOT NULL
                    AND (c."ScheduledDiscoveryAt" IS NULL OR c."ScheduledDiscoveryAt" + make_interval(mins => c."DiscoveryMinutes") <= @now)
                    AND EXISTS (SELECT 1 FROM catalog.discovery_rules u WHERE u."TenantId" = c."TenantId"
                        AND u."ForgeConnectionId" = c."ForgeConnectionId" AND u."Enabled"))
        """;

    internal static NpgsqlParameter[] RunnableParameters(DateTimeOffset now, params NpgsqlParameter[] more) =>
        [new("now", now), new("active", (object)(int)TenantState.Active), .. more];

    // Failures that a later call with the same credential cannot resolve: the run ends with the category.
    public static bool Ends(ForgeErrorCategory category) =>
        category is ForgeErrorCategory.CredentialRejected or ForgeErrorCategory.CredentialExpired
            or ForgeErrorCategory.InsufficientAccess or ForgeErrorCategory.NotFound;

    /// <summary>The idempotency key of the build a change-check run requests for a repository; it deduplicates only that run.</summary>
    public static Guid BuildKey(Guid runId, long repositoryId)
    {
        // The 16 bytes of the run ID followed by the 8 bytes of the repository ID.
        Span<byte> input = stackalloc byte[24];
        runId.TryWriteBytes(input);
        BitConverter.TryWriteBytes(input[16..], repositoryId);
        return new Guid(SHA256.HashData(input)[..16]);
    }
}

/// <summary>
/// Requests the job of every budget scope with a runnable connection and no outstanding job, in BudgetScope order, one batch and one
/// transaction at a time; a busy scope requests its own follow-up. Crosses tenants explicitly.
/// </summary>
public sealed class ForgeSyncDispatchExecutor(CorfedoDbContext db, JobOperations jobs, TimeProvider time) : IJobHandler<DispatchForgeSync>
{
    private const int BatchSize = 500;
    private const string DueSql = "SELECT DISTINCT c.\"BudgetScope\" AS \"Value\" " + ForgeSync.RunnableSql
        + " AND c.\"BudgetScope\" > @after ORDER BY 1 LIMIT @limit";

    public async ValueTask<JobDisposition> RunAsync(DispatchForgeSync args, JobRun run, CancellationToken cancellationToken)
    {
        var after = "";
        while (true)
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var due = await db.Database.SqlQueryRaw<string>(DueSql,
                    ForgeSync.RunnableParameters(time.GetUtcNow(), new NpgsqlParameter("after", after), new NpgsqlParameter("limit", BatchSize)))
                .ToArrayAsync(cancellationToken);
            // A scope whose job is outstanding, scheduled or running, keeps it as it is.
            foreach (var scope in due) await ForgeSync.RequestAsync(db, jobs, scope, RequestMode.IfAbsent, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            if (due.Length < BatchSize) return JobResult.Completed;
            after = due[^1];
        }
    }
}

/// <summary>
/// Owns the synchronization of one budget scope, so connections that spend the same provider allowance never run slices at the same
/// time and take turns: each run gives the runnable connection of the scope served least recently one slice, in that connection's
/// tenant under this job's fence, then requests itself again while the scope has runnable work. The scope's limits are not checked
/// here: each slice's requests are admitted through the scope's budget, and a refused run waits on its own.
/// </summary>
public sealed class ForgeSyncScopeExecutor(CorfedoDbContext db, OperationInvoker invoker, JobOperations jobs, TimeProvider time)
    : IJobHandler<SynchronizeForgeScope>
{
    private const string NextSql = "SELECT c.\"TenantId\", c.\"ForgeConnectionId\" " + ForgeSync.RunnableSql
        + " AND c.\"BudgetScope\" = @scope ORDER BY c.\"SyncServedAt\" NULLS FIRST, c.\"ForgeConnectionId\" LIMIT 1";

    private sealed record Turn
    {
        public Guid TenantId { get; init; }
        public Guid ForgeConnectionId { get; init; }
    }

    public async ValueTask<JobDisposition> RunAsync(SynchronizeForgeScope args, JobRun run, CancellationToken cancellationToken)
    {
        var scope = args.BudgetScope;
        if (await NextAsync(scope, cancellationToken) is not { } turn) return JobResult.Completed;
        var ran = await invoker.InvokeSystemAsync(new RunForgeSyncSlice
        {
            TenantId = turn.TenantId,
            ForgeConnectionId = turn.ForgeConnectionId,
            BudgetScope = scope,
            Job = run,
        }, cancellationToken);

        // Requested while this run holds the job, the request becomes exactly one follow-up run. A connection whose turn found no work is
        // not given the next one at once; the dispatcher finds it again.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await NextAsync(scope, cancellationToken) is { } next && (ran || next.ForgeConnectionId != turn.ForgeConnectionId))
        {
            await ForgeSync.RequestAsync(db, jobs, scope, RequestMode.Merge, cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return JobResult.Completed;
    }

    // Reviewed cross-tenant read: the scope's next connection and its tenant, which binds the slice.
    private async Task<Turn?> NextAsync(string scope, CancellationToken cancellationToken) =>
        (await db.Database.SqlQueryRaw<Turn>(NextSql, ForgeSync.RunnableParameters(time.GetUtcNow(), new NpgsqlParameter("scope", scope)))
            .ToArrayAsync(cancellationToken)).FirstOrDefault();
}

/// <summary>
/// One slice of a connection's synchronization. A short planning transaction under the tenant access lock creates due scheduled runs
/// and picks the work: the connection's categories of work (manual or scheduled, discovery or change check) take turns. Provider calls
/// run with no transaction open; each page or batch of repositories commits in its own fenced transaction, which revalidates the saved
/// configuration it acts on (connection enabled at the planned revision, rule and run unchanged, repository still a candidate at the
/// observed configuration revision). Each page or batch reads the scope's budget with the sync reserve and is admitted through it.
/// A refused request, or a rate limit the forge reports, sets the wait (<c>NotBefore</c>) of the run worked on, so the connection's
/// other runs continue; an unreachable forge sets the connection's <c>SyncNotBefore</c>. No wait consumes a worker retry.
/// </summary>
public sealed class ForgeSyncSliceHandler(CorfedoDbContext db, SecretStorage secrets, ForgeAdapters adapters,
    ForgeSyncOptions options, RepositoryOptions inputOptions, EngineIndexingOptions engine, AuditLog audit, TimeProvider time,
    PlatformEvents events, ILogger<ForgeSyncSliceHandler> logger)
    : IOperationHandler<RunForgeSyncSlice, bool>
{
    // Repositories resolved, then committed, per batch of a change check: one GitHub GraphQL query.
    private const int CheckBatch = 50;
    // Categories of a connection's work in turn order: triggers alternate, and each trigger alternates discovery and change checks.
    private static readonly (SyncTrigger Trigger, SyncRunKind Kind)[] Turns =
    [
        (SyncTrigger.Manual, SyncRunKind.Discovery),
        (SyncTrigger.Scheduled, SyncRunKind.Discovery),
        (SyncTrigger.Manual, SyncRunKind.ChangeCheck),
        (SyncTrigger.Scheduled, SyncRunKind.ChangeCheck),
    ];

    private AuditSource? _source;
    // A slice belongs to one tenant, so its workspace inputs are read once.
    private WorkspaceBuildInputs? _workspace;
    // Why the slice ended and how many pages or repositories it committed, for its log entry.
    private SyncSliceStop _stop = SyncSliceStop.Limit;
    private int _processed;

    private sealed record Plan
    {
        public required Guid TenantId { get; init; }
        public required Guid ConnectionId { get; init; }
        public required long ConnectionRevision { get; init; }
        public required string Origin { get; init; }
        public required string BudgetScope { get; init; }
        public required IForgeAdapter Adapter { get; init; }
        public required ForgeCredential Credential { get; init; }
        public required RevisionResolution Resolution { get; init; }
        public required SyncTrigger Trigger { get; init; }
        public required SyncRunKind Kind { get; init; }
        public required Guid RunId { get; init; }
        public override string ToString() => "Plan { [redacted] }";
    }

    public async ValueTask<bool> Handle(RunForgeSyncSlice request, CancellationToken cancellationToken)
    {
        options.Validate();
        var job = request.Job;
        var plan = await PlanAsync(request.TenantId, request.ForgeConnectionId, request.BudgetScope, job, cancellationToken);
        if (plan is null) return false;

        var deadline = time.GetUtcNow() + options.SliceDuration;
        var started = Stopwatch.GetTimestamp();
        using var requests = ForgeLimitScope.Begin();
        try
        {
            await (plan.Kind == SyncRunKind.Discovery
                ? DiscoverAsync(plan, job, deadline, cancellationToken)
                : CheckAsync(plan, job, deadline, cancellationToken));
            if (_stop == SyncSliceStop.Limit && time.GetUtcNow() >= deadline) _stop = SyncSliceStop.Deadline;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _stop = SyncSliceStop.Cancelled;
            throw;
        }
        catch
        {
            _stop = SyncSliceStop.Error;
            throw;
        }
        finally
        {
            logger.SliceEnded(plan.Kind, plan.Trigger, plan.ConnectionId, plan.RunId, ForgeSync.ScopeKey(plan.BudgetScope), job.Id.Value, job.Attempt,
                _processed, requests.Requests, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, _stop);
            db.ChangeTracker.Clear();
        }

        return true;
    }

    private async Task<WorkspaceBuildInputs> WorkspaceAsync(Plan plan, CancellationToken cancellationToken) =>
        _workspace ??= await BuildInputs.WorkspaceAsync(db, inputOptions, plan.TenantId, cancellationToken);

    private async Task<AuditSource> SourceAsync(Guid tenantId, CancellationToken cancellationToken) =>
        _source ??= AuditSource.Worker(await audit.SystemActorAsync(db, cancellationToken), ForgeSync.JobKind, tenantId);

    private async Task<Plan?> PlanAsync(Guid tenantId, Guid connectionId, string scope, JobRun job, CancellationToken cancellationToken)
    {
        var now = SourceValues.Now(time);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireAsync(db, tenantId, cancellationToken);
        if (!await BuildClaims.TenantActiveAsync(db, cancellationToken)) return null;
        var connection = await db.ForgeConnections.SingleOrDefaultAsync(x => x.ForgeConnectionId == connectionId, cancellationToken);
        // A credential change may have moved the connection to another budget scope since the scope job chose it.
        if (connection is not { Enabled: true } || connection.BudgetScope != scope || connection.SyncNotBefore > now) return null;

        if (ForgeSyncSchedule.NextCheck(connection, now) <= now)
        {
            await SyncRuns.RequestCheckAsync(db, connection, null, now, cancellationToken);
            connection.ScheduledCheckAt = now;
        }

        if (ForgeSyncSchedule.NextDiscovery(connection, now) <= now)
        {
            var rules = await db.DiscoveryRules.Where(x => x.ForgeConnectionId == connectionId && x.Enabled).OrderBy(x => x.RuleId)
                .ToArrayAsync(cancellationToken);
            foreach (var rule in rules)
            {
                await SyncRuns.RequestDiscoveryAsync(db, rule, connection, null, now, audit, await SourceAsync(tenantId, cancellationToken),
                    cancellationToken);
            }

            if (rules.Length > 0) connection.ScheduledDiscoveryAt = now;
        }

        await db.SaveChangesAsync(cancellationToken);

        // A run waiting for a rate limit does not take the turn; the connection's other runs do.
        var discoveries = await (from run in db.DiscoveryRuns
            join rule in db.DiscoveryRules on new { run.TenantId, run.RuleId } equals new { rule.TenantId, rule.RuleId }
            where rule.ForgeConnectionId == connectionId && run.State == DiscoveryState.Active && (run.NotBefore == null || run.NotBefore <= now)
            orderby run.StartedAt, run.RunId select new { run.RunId, run.Trigger }).ToArrayAsync(cancellationToken);
        var check = await db.ChangeCheckRuns.Where(x => x.ForgeConnectionId == connectionId && x.State == ChangeCheckState.Active
                && (x.NotBefore == null || x.NotBefore <= now))
            .Select(x => new { x.RunId, x.Trigger }).SingleOrDefaultAsync(cancellationToken);

        // The turn goes to the category with work that follows the connection's last one, so each such category runs within four slices;
        // without a last turn manual work goes first. The connection's turn is recorded whether or not it found work.
        var last = Array.FindIndex(Turns, x => x.Trigger == connection.LastSyncTrigger && x.Kind == connection.LastSyncSlice);
        var order = last < 0 ? Turns.OrderByDescending(x => x.Trigger) : Turns.Skip(last + 1).Concat(Turns.Take(last + 1));
        var (turn, runId) = order.Select(x => (x, x.Kind == SyncRunKind.Discovery
                ? discoveries.FirstOrDefault(r => r.Trigger == x.Trigger)?.RunId
                : check?.Trigger == x.Trigger ? check.RunId : (Guid?)null))
            .FirstOrDefault(x => x.Item2 is not null);
        connection.SyncServedAt = now;
        if (runId is not null) (connection.LastSyncTrigger, connection.LastSyncSlice) = turn;
        await job.GuardAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (runId is null) return null;

        // Slices read the connection, rules and runs again in each commit; nothing tracked here may stand in for them.
        db.ChangeTracker.Clear();
        var adapter = adapters.Get(connection.Provider, connection.CredentialKind);
        return new()
        {
            TenantId = tenantId,
            ConnectionId = connectionId,
            ConnectionRevision = connection.Revision,
            Origin = connection.ForgeOrigin,
            BudgetScope = connection.BudgetScope,
            Adapter = adapter,
            Credential = await ForgeCredentialReader.ReadAsync(secrets, adapter, connection, cancellationToken),
            Resolution = connection.RevisionResolution ?? RevisionResolution.GraphQL,
            Trigger = turn.Trigger,
            Kind = turn.Kind,
            RunId = runId.Value,
        };
    }

    // The scope's budget with the sync reserve, read at each page or batch so it includes what other processes recorded.
    private Task<ForgeBudget> BudgetAsync(Plan plan, CancellationToken cancellationToken) =>
        ForgeThrottles.BudgetAsync(db, plan.BudgetScope, options.Reserve, time.GetUtcNow(), cancellationToken);

    // The wait of a run after the forge reported a rate limit: the latest time the budget, updated with that response, refuses
    // until, otherwise the failure backoff.
    private DateTimeOffset RateLimitedUntil(ForgeBudget budget, DateTimeOffset now) => budget.RefusesUntil() ?? now + options.FailureBackoff;

    // The budget refused a request: the run worked on waits until the refusal ends, and the observations not yet recorded are recorded.
    // The slice stops as Waiting.
    private async Task<bool> WaitAsync(Plan plan, Guid runId, DateTimeOffset until, IReadOnlyList<ForgeLimitObservation> limits, JobRun job,
        CancellationToken cancellationToken)
    {
        _stop = SyncSliceStop.Waiting;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (plan.Kind == SyncRunKind.Discovery)
        {
            await TenantAccessLock.AcquireAsync(db, plan.TenantId, cancellationToken);
            await db.DiscoveryRuns.Where(x => x.RunId == runId && x.State == DiscoveryState.Active)
                .ExecuteUpdateAsync(x => x.SetProperty(r => r.NotBefore, until), cancellationToken);
        }
        else
        {
            await TenantAccessLock.AcquireSharedAsync(db, plan.TenantId, cancellationToken);
            await db.ChangeCheckRuns.Where(x => x.RunId == runId && x.State == ChangeCheckState.Active)
                .ExecuteUpdateAsync(x => x.SetProperty(r => r.NotBefore, until), cancellationToken);
        }

        await job.GuardAsync(db, cancellationToken);
        await ForgeThrottles.RecordAsync(db, plan.BudgetScope, limits, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private static bool Current(DiscoveryRule rule, DiscoveryRun run, Plan plan) => rule.Enabled && rule.Revision == run.RuleRevision
        && rule.RunGeneration == run.Generation && run.ConnectionRevision == plan.ConnectionRevision;

    // Returns true when the slice stopped to wait.
    private async Task<bool> DiscoverAsync(Plan plan, JobRun job, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        for (var pages = 0; pages < options.PagesPerSlice && time.GetUtcNow() < deadline; pages++)
        {
            var run = await db.DiscoveryRuns.AsNoTracking().SingleOrDefaultAsync(x => x.RunId == plan.RunId, cancellationToken);
            if (run is not { State: DiscoveryState.Active })
            {
                _stop = SyncSliceStop.Finished;
                return false;
            }

            var rule = await db.DiscoveryRules.AsNoTracking().SingleAsync(x => x.RuleId == run.RuleId, cancellationToken);
            if (!Current(rule, run, plan))
            {
                _stop = SyncSliceStop.Changed;
                await EndDiscoveryAsync(plan, run.RunId, null, [], job, cancellationToken);
                return false;
            }

            var budget = await BudgetAsync(plan, cancellationToken);
            using var limits = ForgeLimitScope.Begin(budget);
            ForgeRepositoryPage page;
            DiscoveredEntry[]? entries = null;
            try
            {
                if (rule.ListSize is { } size)
                {
                    // A list page looks up its entries by name; the cursor is the position of the next entry.
                    var start = DiscoveryPages.EntryPosition(run.ProviderCursor);
                    var names = await db.DiscoveryRuleEntries.AsNoTracking().Where(x => x.RuleId == rule.RuleId && x.Position >= start)
                        .OrderBy(x => x.Position).Take(DiscoveryPages.EntriesPerPage).Select(x => x.Name).ToArrayAsync(cancellationToken);
                    // Past the deadline or after a refused lookup no further lookup starts; the page covers the leading entries looked up.
                    var lookups = await plan.Adapter.LookupAsync(plan.Origin, plan.Credential, names, () => time.GetUtcNow() < deadline, cancellationToken);
                    if (lookups.Count == 0 && budget.Refusal is { } none)
                    {
                        return await WaitAsync(plan, run.RunId, none.Until, limits.Observations, job, cancellationToken);
                    }

                    page = new()
                    {
                        Repositories = Array.AsReadOnly(lookups.Where(x => x.Repository is not null).Select(x => x.Repository!)
                            .DistinctBy(x => x.ExternalRepositoryId).ToArray()),
                        NextCursor = start + lookups.Count < size ? (start + lookups.Count).ToString(CultureInfo.InvariantCulture) : null,
                    };
                    entries = [.. lookups.Select(x => new DiscoveredEntry { Repository = x.Repository, Failure = x.Failure })];
                }
                else page = await plan.Adapter.DiscoverAsync(plan.Origin, plan.Credential, rule.Owner, run.ProviderCursor, cancellationToken);
            }
            // A refused page is not committed.
            catch (ForgeBudgetRefusal refusal)
            {
                return await WaitAsync(plan, run.RunId, refusal.Until, limits.Observations, job, cancellationToken);
            }
            catch (ForgeFailure error)
            {
                _stop = SyncSliceStop.Failed;
                return await DiscoveryFailedAsync(plan, run.RunId, error.Category, budget, limits.Observations, job, cancellationToken);
            }

            if (!await CommitPageAsync(plan, run, page, entries, limits.Observations, job, cancellationToken))
            {
                _stop = SyncSliceStop.Changed;
                return false;
            }

            _processed++;
            if (budget.Refusal is { } refused) return await WaitAsync(plan, run.RunId, refused.Until, [], job, cancellationToken);
        }

        return false;
    }

    // False when the page was not accepted because the run, rule or connection changed; the next slice re-plans.
    private async Task<bool> CommitPageAsync(Plan plan, DiscoveryRun observed, ForgeRepositoryPage page, DiscoveredEntry[]? entries,
        IReadOnlyList<ForgeLimitObservation> limits, JobRun job, CancellationToken cancellationToken)
    {
        var now = SourceValues.Now(time);
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await TenantAccessLock.AcquireAsync(db, plan.TenantId, cancellationToken);
            var connection = await db.ForgeConnections.SingleOrDefaultAsync(x => x.ForgeConnectionId == plan.ConnectionId, cancellationToken);
            var run = await db.DiscoveryRuns.SingleOrDefaultAsync(x => x.RunId == observed.RunId, cancellationToken);
            var rule = run is null ? null : await db.DiscoveryRules.SingleOrDefaultAsync(x => x.RuleId == run.RuleId, cancellationToken);
            if (connection is not { Enabled: true } || connection.Revision != plan.ConnectionRevision || rule is null
                || run is not { State: DiscoveryState.Active } || run.NextPage != observed.NextPage || !Current(rule, run, plan)) return false;

            var number = run.NextPage;
            await DiscoveryPages.CommitPageAsync(db, events, rule, connection, run, page, entries, now, cancellationToken);
            ForgeHealth.Succeeded(connection, now);
            var source = await SourceAsync(plan.TenantId, cancellationToken);
            audit.Append(db, source, AuditActions.DiscoveryPageAccepted.For(AuditRef.DiscoveryRun(run.RunId), new() { Page = number }));
            await db.SaveChangesAsync(cancellationToken);

            // A finished run of a rule with automatic indexing gives newly linked repositories their first build through a change check.
            if (run.State != DiscoveryState.Active && rule.IndexAutomatically && await SyncCandidates.NeverIndexedAsync(db, rule, cancellationToken) > 0)
            {
                await SyncRuns.RequestCheckAsync(db, connection, null, now, cancellationToken);
            }

            await job.GuardAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await ForgeThrottles.RecordAsync(db, plan.BudgetScope, limits, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch (OperationFailure error) when (error.Code is FailureCode.Unavailable or FailureCode.Conflict)
        {
            // A page beyond platform bounds or list entries out of step with the rule cannot be accepted by a later slice either.
            db.ChangeTracker.Clear();
            await EndDiscoveryAsync(plan, observed.RunId, ForgeErrorCategory.InvalidResponse, limits, job, cancellationToken);
            return false;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    // Records a provider failure on the run and the connection. A failure the credential cannot recover from ends the run, and so does
    // a page the platform cannot read: retrying it in the same run would hold the connection's discovery turn, while the next scheduled
    // or manual run starts afresh with the accepted pages kept. A rate limit keeps the run active and the run waits; an unreachable
    // forge keeps it active and the connection waits. Returns true when the slice waits.
    private async Task<bool> DiscoveryFailedAsync(Plan plan, Guid runId, ForgeErrorCategory category, ForgeBudget budget,
        IReadOnlyList<ForgeLimitObservation> limits, JobRun job, CancellationToken cancellationToken)
    {
        if (ForgeSync.Ends(category) || category == ForgeErrorCategory.InvalidResponse)
        {
            await EndDiscoveryAsync(plan, runId, category, limits, job, cancellationToken);
            return false;
        }

        var now = SourceValues.Now(time);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireAsync(db, plan.TenantId, cancellationToken);
        var run = await db.DiscoveryRuns.SingleOrDefaultAsync(x => x.RunId == runId && x.State == DiscoveryState.Active, cancellationToken);
        var limited = category == ForgeErrorCategory.RateLimited;
        if (run is not null)
        {
            run.FailureCategory = category;
            run.FailedAt = now;
            if (limited) run.NotBefore = RateLimitedUntil(budget, now);
        }

        var connection = await db.ForgeConnections.SingleAsync(x => x.ForgeConnectionId == plan.ConnectionId, cancellationToken);
        ForgeHealth.Failed(connection, category, now);
        await ForgeThrottles.RecordAsync(db, plan.BudgetScope, limits, cancellationToken);
        if (!limited) connection.SyncNotBefore = now + options.FailureBackoff;
        await job.GuardAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        db.ChangeTracker.Clear();
        return true;
    }

    // Cancels an active discovery run: its rule or connection changed (no category) or the provider refused it (with the category).
    private async Task EndDiscoveryAsync(Plan plan, Guid runId, ForgeErrorCategory? category, IReadOnlyList<ForgeLimitObservation> limits,
        JobRun job, CancellationToken cancellationToken)
    {
        var now = SourceValues.Now(time);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireAsync(db, plan.TenantId, cancellationToken);
        var run = await db.DiscoveryRuns.SingleOrDefaultAsync(x => x.RunId == runId && x.State == DiscoveryState.Active, cancellationToken);
        if (run is not null)
        {
            run.State = DiscoveryState.Cancelled;
            run.CompletedAt = now;
            if (category is { } failure)
            {
                run.FailureCategory = failure;
                run.FailedAt = now;
            }
        }

        if (category is { } failed)
        {
            var connection = await db.ForgeConnections.SingleAsync(x => x.ForgeConnectionId == plan.ConnectionId, cancellationToken);
            ForgeHealth.Failed(connection, failed, now);
        }

        await job.GuardAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await ForgeThrottles.RecordAsync(db, plan.BudgetScope, limits, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        db.ChangeTracker.Clear();
    }

    private sealed record Observed
    {
        public required SyncCandidate Candidate { get; init; }
        public string? Commit { get; init; }
        // The resolved revision, absent for a commit selector decided without the provider.
        public ForgeRevision? Revision { get; init; }
        public ForgeErrorCategory? Failure { get; init; }
        public bool Empty { get; init; }
        // The forge's answer to the lookup by forge ID, absent for a commit selector decided without the provider.
        public ForgeRevisionResult? Answer { get; init; }
    }

    // A full SHA-1 (40 hex digits) or SHA-256 (64 hex digits) commit ID.
    private static bool CommitSelector(string selector) => selector.Length is 40 or 64 && selector.All(char.IsAsciiHexDigit);

    // Returns true when the slice stopped to wait.
    private async Task<bool> CheckAsync(Plan plan, JobRun job, DateTimeOffset deadline, CancellationToken cancellationToken)
    {
        for (var processed = 0; processed < options.RepositoriesPerSlice && time.GetUtcNow() < deadline;)
        {
            var run = await db.ChangeCheckRuns.AsNoTracking().SingleOrDefaultAsync(x => x.RunId == plan.RunId, cancellationToken);
            if (run is not { State: ChangeCheckState.Active })
            {
                _stop = SyncSliceStop.Finished;
                return false;
            }

            int? total = run is { LastRepositoryId: 0, RepositoriesChecked: 0 }
                ? await SyncCandidates.Query(db, plan.ConnectionId).CountAsync(cancellationToken) : null;
            var candidates = await SyncCandidates.Query(db, plan.ConnectionId, run.LastRepositoryId)
                .Take(Math.Min(CheckBatch, options.RepositoriesPerSlice - processed)).AsNoTracking().ToArrayAsync(cancellationToken);
            if (candidates.Length == 0)
            {
                _stop = SyncSliceStop.Finished;
                await CompleteCheckAsync(plan, run, total, job, cancellationToken);
                return false;
            }

            // A commit selector never changes: it is resolved only when its build would be requested, to confirm the repository.
            var ids = candidates.Select(x => x.RepositoryId).ToArray();
            var current = await db.IndexBuilds.AsNoTracking()
                .Where(b => ids.Contains(b.RepositoryId)
                    && db.Repositories.Any(r => r.RepositoryId == b.RepositoryId && r.DesiredGeneration == b.Generation))
                .ToDictionaryAsync(x => x.RepositoryId, cancellationToken);
            var serving = await (from publication in db.RepositoryPublications
                                 join build in db.IndexBuilds on publication.ServingBuildId equals build.BuildId
                                 where ids.Contains(publication.RepositoryId) select build)
                .AsNoTracking().ToDictionaryAsync(x => x.RepositoryId, cancellationToken);
            var workspace = await WorkspaceAsync(plan, cancellationToken);
            var observed = new Observed?[candidates.Length];
            var requests = new List<(int Index, ForgeRevisionRequest Request)>();
            for (var index = 0; index < candidates.Length; index++)
            {
                var candidate = candidates[index];
                if (CommitSelector(candidate.RefSelector) && current.TryGetValue(candidate.RepositoryId, out var build)
                    && BuildCommits.Decide(build, serving.GetValueOrDefault(candidate.RepositoryId), candidate.RefSelector.ToLowerInvariant(),
                        BuildInputs.Hashes(candidate.SettingsHash, candidate.Name, workspace, engine.OutputRevision)) != BuildDecision.Request)
                {
                    observed[index] = new() { Candidate = candidate, Commit = candidate.RefSelector.ToLowerInvariant() };
                }
                else
                {
                    requests.Add((index, new()
                    {
                        Repository = new()
                        {
                            ExternalRepositoryId = candidate.ExternalRepositoryId,
                            ExternalGlobalId = candidate.ExternalGlobalId,
                            Name = candidate.Name,
                            Visibility = candidate.Visibility,
                        },
                        Reference = candidate.RefSelector,
                    }));
                }
            }

            var budget = await BudgetAsync(plan, cancellationToken);
            using var limits = ForgeLimitScope.Begin(budget);
            // Past the deadline or after a refused request no further repository starts; the batch commits the leading candidates it decided.
            var results = requests.Count == 0 ? []
                : await plan.Adapter.ResolveRevisionsAsync(plan.Origin, plan.Credential, [.. requests.Select(x => x.Request)], plan.Resolution,
                    () => time.GetUtcNow() < deadline, cancellationToken);
            ForgeErrorCategory? stop = null;
            var stopAt = candidates.Length;
            for (var position = 0; position < requests.Count; position++)
            {
                var (index, _) = requests[position];
                if (position >= results.Count)
                {
                    stopAt = index;
                    break;
                }

                var result = results[position];
                // A rejected credential or an exhausted limit says nothing about the repository; the check stops before it.
                if (result.Failure is ForgeErrorCategory.CredentialRejected or ForgeErrorCategory.CredentialExpired or ForgeErrorCategory.RateLimited)
                {
                    stop = result.Failure;
                    stopAt = index;
                    break;
                }

                observed[index] = new()
                {
                    Candidate = candidates[index],
                    Commit = result.Revision?.Commit,
                    Revision = result.Revision,
                    Empty = result.Empty,
                    Answer = result,
                    // A disabled repository cannot be resolved or cloned; it is reported like a missing ref.
                    Failure = result.Disabled ? ForgeErrorCategory.NotFound : result.Failure,
                };
            }

            var batch = observed.Take(stopAt).Select(x => x!).ToArray();
            if (batch.Length > 0 && !await CommitChecksAsync(plan, run, batch, total, limits.Observations, job, cancellationToken))
            {
                _stop = SyncSliceStop.Changed;
                return false;
            }

            processed += batch.Length;
            _processed = processed;
            if (stop is { } category)
            {
                _stop = SyncSliceStop.Failed;
                return await CheckStoppedAsync(plan, run.RunId, category, budget, limits.Observations, job, cancellationToken);
            }

            if (budget.Refusal is { } refusal)
            {
                return await WaitAsync(plan, run.RunId, refusal.Until, batch.Length > 0 ? [] : limits.Observations, job, cancellationToken);
            }
        }

        return false;
    }

    // Commits one batch: the check fields of each repository and the builds the decision requests. False when the connection or
    // the run changed; repositories that are no longer candidates at the observed configuration are passed over.
    private async Task<bool> CommitChecksAsync(Plan plan, ChangeCheckRun observed, Observed[] batch, int? total,
        IReadOnlyList<ForgeLimitObservation> limits, JobRun job, CancellationToken cancellationToken)
    {
        var now = SourceValues.Now(time);
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await TenantAccessLock.AcquireSharedAsync(db, plan.TenantId, cancellationToken);
            var locked = new Dictionary<long, Repository>();
            foreach (var item in batch.OrderBy(x => x.Candidate.RepositoryId))
            {
                if (await RepositoryLock.AcquireAsync(db, plan.TenantId, item.Candidate.RepositoryId, cancellationToken) is { } repository)
                {
                    locked[repository.RepositoryId] = repository;
                }
            }

            var connection = await db.ForgeConnections.AsNoTracking()
                .SingleOrDefaultAsync(x => x.ForgeConnectionId == plan.ConnectionId, cancellationToken);
            var run = await db.ChangeCheckRuns.SingleOrDefaultAsync(x => x.RunId == observed.RunId, cancellationToken);
            if (connection is not { Enabled: true } || connection.Revision != plan.ConnectionRevision
                || run is not { State: ChangeCheckState.Active } || run.LastRepositoryId != observed.LastRepositoryId) return false;

            var ids = batch.Select(x => x.Candidate.RepositoryId).ToArray();
            var candidates = await SyncCandidates.Query(db, plan.ConnectionId, observed.LastRepositoryId).Where(x => ids.Contains(x.RepositoryId))
                .AsNoTracking().ToDictionaryAsync(x => x.RepositoryId, cancellationToken);
            if (total is { } count) run.RepositoriesToCheck = count;
            var links = await db.RepositoryConnections.Where(x => x.ForgeConnectionId == plan.ConnectionId && ids.Contains(x.RepositoryId))
                .ToDictionaryAsync(x => x.RepositoryId, cancellationToken);
            var resolved = false;
            var workspace = await WorkspaceAsync(plan, cancellationToken);
            foreach (var item in batch)
            {
                var id = item.Candidate.RepositoryId;
                run.LastRepositoryId = Math.Max(run.LastRepositoryId, id);
                if (!locked.TryGetValue(id, out var repository) || !candidates.TryGetValue(id, out var candidate)
                    || candidate.ConfigurationRevision != item.Candidate.ConfigurationRevision) continue;

                run.RepositoriesChecked++;
                repository.LastCheckedAt = now;
                if (links.TryGetValue(id, out var link)) RepositoryForgePresence.Observe(link, item.Answer, now);
                // A repository without commits has nothing to build; the first check after its first push requests the build.
                if (item.Empty)
                {
                    resolved = true;
                    repository.LastSeenCommit = null;
                    repository.LastCheckFailure = null;
                    repository.LastCheckFailedAt = null;
                    continue;
                }

                if (item.Failure is { } failure || item.Commit is not { } commit)
                {
                    repository.LastCheckFailure = item.Failure ?? ForgeErrorCategory.InvalidResponse;
                    repository.LastCheckFailedAt = now;
                    run.RepositoriesFailed++;
                    continue;
                }

                resolved |= item.Revision is not null;
                if (item.Revision is { } current) repository.ExternalGlobalId = current.Repository.ExternalGlobalId;
                repository.LastCheckFailure = null;
                repository.LastCheckFailedAt = null;
                if (repository.LastSeenCommit is { } seen && seen != commit) run.RepositoriesChanged++;
                repository.LastSeenCommit = commit;
                var first = repository.DesiredGeneration == 0;
                // Only a new commit is requested: inputs that changed at the same commit are the rebuild reconciler's, and a build the serving
                // build already covers (a ref moved back) is no longer needed.
                var decision = first ? BuildDecision.Request
                    : await BuildCommits.DecideAsync(db, repository,
                        BuildInputs.Hashes(candidate.SettingsHash, repository.CurrentName, workspace, engine.OutputRevision), commit, cancellationToken);
                if (decision == BuildDecision.Restorable)
                {
                    await BuildCommits.CancelAsync(db, audit, await SourceAsync(plan.TenantId, cancellationToken), repository, cancellationToken);
                }

                if (decision != BuildDecision.Request) continue;
                // A first build needs a rule that still gives it automatically; a commit selector decided locally waits for the next run.
                if ((first && candidate.FirstBuildRuleId is null) || item.Revision is not { } revision) continue;

                var configuration = await db.RepositoryIndexConfigurations.SingleAsync(x => x.RepositoryId == id, cancellationToken);
                await BuildCommits.CommitAsync(db, events, audit, await SourceAsync(plan.TenantId, cancellationToken), now, new()
                {
                    Repository = repository,
                    Configuration = configuration,
                    Inputs = BuildInputs.For(configuration, repository.CurrentName, workspace, engine.OutputRevision),
                    Source = new ResolvedCommit { Revision = revision },
                    IdempotencyKey = ForgeSync.BuildKey(run.RunId, id),
                    Origin = first ? IndexBuildOrigin.AutomaticFirstBuild : IndexBuildOrigin.ChangeCheck,
                    DiscoveryRuleId = first ? candidate.FirstBuildRuleId : null,
                    ForgeConnectionId = first ? null : plan.ConnectionId,
                }, cancellationToken);
                run.BuildsRequested++;
            }

            await job.GuardAsync(db, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await RepositoryForgePresence.UpdateAsync(db, events, plan.TenantId, [.. links.Keys.Where(locked.ContainsKey)], cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            // The connection row is written last, after the catalogue lock that a repository rename or presence change takes.
            await ForgeThrottles.RecordAsync(db, plan.BudgetScope, limits, cancellationToken);
            if (resolved) await ForgeHealth.RecordAsync(db, plan.ConnectionId, null, now, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        finally
        {
            db.ChangeTracker.Clear();
        }
    }

    // A rejected credential ends the check with its category; a rate limit the forge reported keeps it active and the run waits.
    private async Task<bool> CheckStoppedAsync(Plan plan, Guid runId, ForgeErrorCategory category, ForgeBudget budget,
        IReadOnlyList<ForgeLimitObservation> limits, JobRun job, CancellationToken cancellationToken)
    {
        var now = SourceValues.Now(time);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireSharedAsync(db, plan.TenantId, cancellationToken);
        var run = await db.ChangeCheckRuns.SingleOrDefaultAsync(x => x.RunId == runId && x.State == ChangeCheckState.Active, cancellationToken);
        var ends = ForgeSync.Ends(category);
        if (run is not null && ends)
        {
            run.State = ChangeCheckState.Cancelled;
            run.FailureCategory = category;
            run.CompletedAt = now;
        }
        else if (run is not null)
        {
            run.NotBefore = RateLimitedUntil(budget, now);
        }

        await job.GuardAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await ForgeThrottles.RecordAsync(db, plan.BudgetScope, limits, cancellationToken);
        await ForgeHealth.RecordAsync(db, plan.ConnectionId, category, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        db.ChangeTracker.Clear();
        return !ends;
    }

    // Completes a check that has no candidates left. A scheduled check that requested nothing and had no failures is not kept.
    private async Task CompleteCheckAsync(Plan plan, ChangeCheckRun observed, int? total, JobRun job, CancellationToken cancellationToken)
    {
        var now = SourceValues.Now(time);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireSharedAsync(db, plan.TenantId, cancellationToken);
        var run = await db.ChangeCheckRuns.SingleOrDefaultAsync(x => x.RunId == observed.RunId, cancellationToken);
        if (run is not { State: ChangeCheckState.Active } || run.LastRepositoryId != observed.LastRepositoryId) return;
        if (total is { } count) run.RepositoriesToCheck = count;
        run.State = ChangeCheckState.Completed;
        run.CompletedAt = now;
        if (run is { Trigger: SyncTrigger.Scheduled, BuildsRequested: 0, RepositoriesFailed: 0 }) db.ChangeCheckRuns.Remove(run);
        await job.GuardAsync(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await db.ForgeConnections.Where(x => x.ForgeConnectionId == plan.ConnectionId)
            .ExecuteUpdateAsync(x => x.SetProperty(c => c.LastChangeCheckAt, now), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        db.ChangeTracker.Clear();
    }
}

/// <summary>
/// Why a slice ended: its page or repository limit, the deadline, a budget refusal (the run waits), the run finishing, a change to what
/// it acts on, a provider failure (which waits or ends the run), an unexpected exception or cancellation (left to the worker).
/// </summary>
internal enum SyncSliceStop { Limit, Deadline, Waiting, Finished, Changed, Failed, Error, Cancelled }

internal static partial class ForgeSyncLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Forge sync slice {Kind} ({Trigger}) of connection {ConnectionId} run {RunId} for {ScopeKey} job {JobId} attempt {Attempt} committed {Processed} pages or repositories with forge requests per bucket {Requests} in {ElapsedMs} ms and stopped: {Stop}.")]
    internal static partial void SliceEnded(this ILogger logger, SyncRunKind kind, SyncTrigger trigger, Guid connectionId, Guid runId,
        string scopeKey, Guid jobId, int attempt, int processed, string requests, long elapsedMs, SyncSliceStop stop);
}
