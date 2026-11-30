using System.Globalization;
using Corfedo.Contracts.Sources;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Sources.Connections;
using Corfedo.Runtime.Audit;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Sources.Sync;

/// <summary>
/// Runs are the synchronization queue: an active run is work the Worker still has to do. A request while the same work is active
/// joins that run; a manual request turns a scheduled run into a manual one, so it is listed and attributed.
/// </summary>
internal static class SyncRuns
{
    /// <summary>The connection's active change check, created when there is none. The caller holds the tenant access lock.</summary>
    public static async Task<ChangeCheckRun> RequestCheckAsync(CorfedoDbContext db, ForgeConnection connection, Guid? requestedBy, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var run = await db.ChangeCheckRuns.SingleOrDefaultAsync(x => x.ForgeConnectionId == connection.ForgeConnectionId && x.State == ChangeCheckState.Active,
            cancellationToken);
        if (run is null)
        {
            run = new() { RunId = Guid.CreateVersion7(), TenantId = connection.TenantId, ForgeConnectionId = connection.ForgeConnectionId,
                ConnectionRevision = connection.Revision, StartedAt = now };
            db.ChangeCheckRuns.Add(run);
        }
        if (requestedBy is { } member && run.Trigger == SyncTrigger.Scheduled)
        {
            run.Trigger = SyncTrigger.Manual;
            run.RequestedBy = member;
        }
        return run;
    }

    /// <summary>The rule's active discovery run, started when there is none. The caller holds the tenant access lock.</summary>
    public static async Task<DiscoveryRun> RequestDiscoveryAsync(CorfedoDbContext db, DiscoveryRule rule, ForgeConnection connection, Guid? requestedBy,
        DateTimeOffset now, AuditLog audit, AuditSource source, CancellationToken cancellationToken)
    {
        var run = await db.DiscoveryRuns.SingleOrDefaultAsync(x => x.RuleId == rule.RuleId && x.State == DiscoveryState.Active, cancellationToken);
        if (run is null)
        {
            rule.RunGeneration = checked(rule.RunGeneration + 1);
            run = new() { RunId = Guid.CreateVersion7(), TenantId = rule.TenantId, RuleId = rule.RuleId, RuleRevision = rule.Revision,
                ConnectionRevision = connection.Revision, Generation = rule.RunGeneration, StartedAt = now };
            db.DiscoveryRuns.Add(run);
            audit.Append(db, source, AuditActions.DiscoveryRunStarted.For(AuditRef.DiscoveryRun(run.RunId)));
        }
        if (requestedBy is { } member && run.Trigger == SyncTrigger.Scheduled)
        {
            run.Trigger = SyncTrigger.Manual;
            run.RequestedBy = member;
        }
        return run;
    }

    public static async Task<SyncActivitySnapshot> SnapshotAsync(CorfedoDbContext db, object run, DateTimeOffset now, CancellationToken cancellationToken) =>
        (await SnapshotsAsync(db, [run], now, cancellationToken))[0];

    /// <summary>Snapshots of discovery and change-check runs, with rule and member names and any wait for the provider limit.</summary>
    public static async Task<SyncActivitySnapshot[]> SnapshotsAsync(CorfedoDbContext db, IReadOnlyList<object> runs, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var ruleIds = runs.OfType<DiscoveryRun>().Select(x => x.RuleId).Distinct().ToArray();
        var rules = await db.DiscoveryRules.AsNoTracking().Where(x => ruleIds.Contains(x.RuleId))
            .ToDictionaryAsync(x => x.RuleId, x => (x.Name, x.ForgeConnectionId), cancellationToken);
        var members = runs.Select(x => x switch { DiscoveryRun d => d.RequestedBy, ChangeCheckRun c => c.RequestedBy, _ => null })
            .OfType<Guid>().Distinct().ToArray();
        var names = await db.Memberships.AsNoTracking().Where(x => members.Contains(x.ActorId))
            .ToDictionaryAsync(x => x.ActorId, x => x.DisplayName, cancellationToken);
        var connectionIds = runs.Select(x => x switch { DiscoveryRun d => rules.GetValueOrDefault(d.RuleId).ForgeConnectionId,
            ChangeCheckRun c => c.ForgeConnectionId, _ => Guid.Empty })
            .Distinct().ToArray();
        var blocks = await (from connection in db.ForgeConnections
            where connectionIds.Contains(connection.ForgeConnectionId)
            select new
            {
                connection.ForgeConnectionId,
                Blocked = db.ForgeThrottles.Where(x => x.BudgetScope == connection.BudgetScope && x.BlockedUntil > now).Max(x => x.BlockedUntil)
            }).ToDictionaryAsync(x => x.ForgeConnectionId, x => x.Blocked, cancellationToken);
        string? Name(Guid? member) => member is { } id ? names.GetValueOrDefault(id) : null;
        // An active run waits for the rate limit until its own wait or, when that ends later, the scope's hard block.
        DateTimeOffset? Waiting(DateTimeOffset? notBefore, Guid connectionId) =>
            new[] { notBefore > now ? notBefore : null, blocks.GetValueOrDefault(connectionId) }.Max();
        return runs.Select(x => x switch
        {
            DiscoveryRun run => new SyncActivitySnapshot
            {
                RunId = run.RunId, Kind = SourceSyncKind.Discovery, ForgeConnectionId = rules.GetValueOrDefault(run.RuleId).ForgeConnectionId, RuleId = run.RuleId,
                RuleName = rules.GetValueOrDefault(run.RuleId).Name, Trigger = (SourceSyncTrigger)run.Trigger, RequestedBy = run.RequestedBy,
                RequestedByName = Name(run.RequestedBy), Status = (SourceSyncStatus)run.State, StartedAt = run.StartedAt, CompletedAt = run.CompletedAt,
                FailureCategory = run.FailureCategory is { } category ? SourceValues.Category(category) : null,
                WaitingUntil = run.State == DiscoveryState.Active ? Waiting(run.NotBefore, rules.GetValueOrDefault(run.RuleId).ForgeConnectionId) : null,
                NextPage = run.NextPage, RepositoriesSeen = run.RepositoriesSeen, RepositoriesSelected = run.RepositoriesSelected,
                RepositoriesAdded = run.RepositoriesAdded, RepositoriesNoLongerMatched = run.RepositoriesNoLongerMatched, RepositoriesUnavailable = run.RepositoriesUnavailable
            },
            ChangeCheckRun run => new SyncActivitySnapshot
            {
                RunId = run.RunId, Kind = SourceSyncKind.ChangeCheck, ForgeConnectionId = run.ForgeConnectionId, Trigger = (SourceSyncTrigger)run.Trigger,
                RequestedBy = run.RequestedBy, RequestedByName = Name(run.RequestedBy),
                Status = run.State switch { ChangeCheckState.Active => SourceSyncStatus.Active, ChangeCheckState.Completed => SourceSyncStatus.Completed,
                    _ => SourceSyncStatus.Cancelled },
                StartedAt = run.StartedAt, CompletedAt = run.CompletedAt, FailureCategory = run.FailureCategory is { } category ? SourceValues.Category(category) : null,
                WaitingUntil = run.State == ChangeCheckState.Active ? Waiting(run.NotBefore, run.ForgeConnectionId) : null,
                RepositoriesChecked = run.RepositoriesChecked, RepositoriesToCheck = run.RepositoriesToCheck,
                RepositoriesChanged = run.RepositoriesChanged, BuildsRequested = run.BuildsRequested, RepositoriesFailed = run.RepositoriesFailed
            },
            _ => throw new ArgumentException("Not a synchronization run.", nameof(runs))
        }).ToArray();
    }
}

internal static class SyncActivityCursor
{
    public static string Write(DateTimeOffset startedAt, Guid runId) =>
        startedAt.UtcTicks.ToString(CultureInfo.InvariantCulture) + "." + runId.ToString("N");
    public static (DateTimeOffset StartedAt, Guid RunId) Read(string cursor)
    {
        var parts = cursor.Split('.');
        if (parts.Length != 2 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks > DateTimeOffset.MaxValue.UtcTicks || !Guid.TryParseExact(parts[1], "N", out var runId))
            throw new OperationFailure(FailureCode.InvalidArgument, "Use a cursor from a previous page.");
        return (new DateTimeOffset(ticks, TimeSpan.Zero), runId);
    }
}
