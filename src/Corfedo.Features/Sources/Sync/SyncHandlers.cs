using System.Data;
using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Sources;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Features.Sources.Connections;
using Corfedo.Features.Sources.Forge;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Features.Sources.Sync;

public sealed class SaveForgeConnectionSyncHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor invocation, ForgeAdapters adapters,
    ForgeSyncOptions sync, AuditLog audit, AuditSource source, TimeProvider time)
    : IOperationHandler<SaveForgeConnectionSyncRequest, SaveForgeConnectionSyncResponse>
{
    public async ValueTask<SaveForgeConnectionSyncResponse> Handle(SaveForgeConnectionSyncRequest request, CancellationToken cancellationToken)
    {
        var now = SourceValues.Now(time);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireAsync(db, invocation.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        var connection = await ForgeConnectionReads.ConnectionAsync(db, request.ForgeConnectionId, cancellationToken);
        if (connection.Revision != request.ExpectedRevision) throw new OperationFailure(FailureCode.RevisionChanged, "The forge connection changed. Reload before editing.");
        var minimums = sync.Minimums(connection.Provider);
        if (request.ChangeCheckMinutes is { } check && TimeSpan.FromMinutes(check) < minimums.ChangeCheck
            || request.DiscoveryMinutes is { } discovery && TimeSpan.FromMinutes(discovery) < minimums.Discovery)
            throw new OperationFailure(FailureCode.InvalidArgument, "This installation checks for changes at most every "
                + minimums.ChangeCheck.TotalMinutes + " minutes and finds new repositories at most every " + minimums.Discovery.TotalMinutes + " minutes for this forge.");
        var detail = new ForgeSyncChangedDetail
        {
            ChangeCheckMinutes = AuditChange.Of(connection.ChangeCheckMinutes, request.ChangeCheckMinutes),
            DiscoveryMinutes = AuditChange.Of(connection.DiscoveryMinutes, request.DiscoveryMinutes)
        };
        connection.ChangeCheckMinutes = request.ChangeCheckMinutes;
        connection.DiscoveryMinutes = request.DiscoveryMinutes;
        connection.Revision = checked(connection.Revision + 1);
        // A schedule change keeps the connection's active discovery runs, which otherwise end when the connection changes.
        await (from run in db.DiscoveryRuns join rule in db.DiscoveryRules on new { run.TenantId, run.RuleId } equals new { rule.TenantId, rule.RuleId }
                where rule.ForgeConnectionId == connection.ForgeConnectionId && run.State == DiscoveryState.Active select run)
            .ExecuteUpdateAsync(x => x.SetProperty(r => r.ConnectionRevision, connection.Revision), cancellationToken);
        audit.Append(db, source, AuditActions.ForgeSyncChanged.For(AuditRef.ForgeConnection(connection.ForgeConnectionId, connection.Name), detail).WithTime(now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Connection = await ForgeConnectionReads.SnapshotAsync(db, adapters, sync, connection, now, cancellationToken) };
    }
}

/// <summary>
/// Records a manual discovery or change check as the connection's active run (joining one that is already active) and clears the
/// connection's wait after a failure and the requested runs' rate-limit waits; the budget scope's rate limits still apply when the run's
/// requests are admitted. The Worker's dispatcher picks it up.
/// </summary>
public sealed class RequestForgeSyncHandler(CorfedoDbContext db, IApplicationAccess authorization, ICurrentActor invocation, AuditLog audit,
    AuditSource source, TimeProvider time) : IOperationHandler<RequestForgeSyncRequest, RequestForgeSyncResponse>
{
    public async ValueTask<RequestForgeSyncResponse> Handle(RequestForgeSyncRequest request, CancellationToken cancellationToken)
    {
        var now = SourceValues.Now(time);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireAsync(db, invocation.TenantId, cancellationToken);
        await authorization.RequireDeclaredAsync(cancellationToken);
        var connection = await ForgeConnectionReads.ConnectionAsync(db, request.ForgeConnectionId, cancellationToken);
        if (!connection.Enabled) throw new OperationFailure(FailureCode.Conflict, "Enable the forge connection before synchronizing it.");
        object run;
        if (request.Kind == SourceSyncKind.ChangeCheck)
        {
            var check = await SyncRuns.RequestCheckAsync(db, connection, invocation.ActorId, now, cancellationToken);
            check.NotBefore = null;
            run = check;
        }
        else
        {
            var rules = await db.DiscoveryRules.Where(x => x.ForgeConnectionId == connection.ForgeConnectionId && x.Enabled
                && (request.RuleId == null || x.RuleId == request.RuleId)).OrderBy(x => x.Name).ThenBy(x => x.RuleId).ToArrayAsync(cancellationToken);
            if (rules.Length == 0)
                throw new OperationFailure(FailureCode.Conflict, request.RuleId is null ? "The forge connection has no enabled discovery rules."
                    : "The discovery rule is not an enabled rule of this connection.");
            var runs = new List<DiscoveryRun>(rules.Length);
            foreach (var rule in rules) runs.Add(await SyncRuns.RequestDiscoveryAsync(db, rule, connection, invocation.ActorId, now, audit, source, cancellationToken));
            foreach (var discovery in runs) discovery.NotBefore = null;
            run = runs[0];
        }
        connection.SyncNotBefore = null;
        audit.Append(db, source, AuditActions.ForgeSyncRequested.For(AuditRef.ForgeConnection(connection.ForgeConnectionId, connection.Name)).WithTime(now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new() { Run = await SyncRuns.SnapshotAsync(db, run, now, cancellationToken) };
    }
}

public sealed class ListSyncActivityHandler(CorfedoDbContext db, TimeProvider time) : IOperationHandler<ListSyncActivityRequest, ListSyncActivityResponse>
{
    public async ValueTask<ListSyncActivityResponse> Handle(ListSyncActivityRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var (startedAt, runId) = request.Cursor is { } cursor ? SyncActivityCursor.Read(cursor) : (DateTimeOffset.MaxValue, Guid.Empty);
        var take = request.Limit + 1;
        var runs = new List<(DateTimeOffset StartedAt, Guid RunId, object Run)>();
        if (request.Kind != SourceSyncKind.ChangeCheck)
        {
            var discovery = from run in db.DiscoveryRuns.AsNoTracking()
                join rule in db.DiscoveryRules on new { run.TenantId, run.RuleId } equals new { rule.TenantId, rule.RuleId }
                where (request.ForgeConnectionId == null || rule.ForgeConnectionId == request.ForgeConnectionId)
                    && (request.RuleId == null || run.RuleId == request.RuleId)
                    && (run.StartedAt < startedAt || run.StartedAt == startedAt && run.RunId.CompareTo(runId) < 0)
                orderby run.StartedAt descending, run.RunId descending
                select run;
            runs.AddRange((await discovery.Take(take).ToArrayAsync(cancellationToken)).Select(x => (x.StartedAt, x.RunId, (object)x)));
        }
        if (request.Kind != SourceSyncKind.Discovery && request.RuleId is null)
        {
            var checks = db.ChangeCheckRuns.AsNoTracking().Where(x => (request.ForgeConnectionId == null || x.ForgeConnectionId == request.ForgeConnectionId)
                    && (x.StartedAt < startedAt || x.StartedAt == startedAt && x.RunId.CompareTo(runId) < 0))
                .OrderByDescending(x => x.StartedAt).ThenByDescending(x => x.RunId);
            runs.AddRange((await checks.Take(take).ToArrayAsync(cancellationToken)).Select(x => (x.StartedAt, x.RunId, (object)x)));
        }
        // Both tables order runs by start time, then by ID as PostgreSQL compares UUIDs.
        var page = runs.OrderByDescending(x => x.StartedAt).ThenByDescending(x => x.RunId.ToString("N"), StringComparer.Ordinal).Take(take).ToArray();
        var more = page.Length > request.Limit;
        var listed = page.Take(request.Limit).ToArray();
        return new()
        {
            Runs = Array.AsReadOnly(await SyncRuns.SnapshotsAsync(db, [.. listed.Select(x => x.Run)], SourceValues.Now(time), cancellationToken)),
            NextCursor = more ? SyncActivityCursor.Write(listed[^1].StartedAt, listed[^1].RunId) : null
        };
    }
}

public sealed class GetSyncActivityHandler(CorfedoDbContext db, TimeProvider time) : IOperationHandler<GetSyncActivityRequest, GetSyncActivityResponse>
{
    public async ValueTask<GetSyncActivityResponse> Handle(GetSyncActivityRequest request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        object run = await db.DiscoveryRuns.AsNoTracking().SingleOrDefaultAsync(x => x.RunId == request.RunId, cancellationToken)
            ?? (object?)await db.ChangeCheckRuns.AsNoTracking().SingleOrDefaultAsync(x => x.RunId == request.RunId, cancellationToken)
            ?? throw new OperationFailure(FailureCode.PermissionDenied, "The synchronization run is not available in this tenant.");
        return new() { Run = await SyncRuns.SnapshotAsync(db, run, SourceValues.Now(time), cancellationToken) };
    }
}
