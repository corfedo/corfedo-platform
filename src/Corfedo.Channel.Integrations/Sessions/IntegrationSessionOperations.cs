using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Corfedo.Channel.Integrations.Inbound.Processing;
using Corfedo.Features.Integrations.Inbox;
using Microsoft.EntityFrameworkCore;
using Corfedo.Work;

namespace Corfedo.Channel.Integrations.Sessions;

/// <summary>An external session of an installation: for Slack one thread, for Teams one conversation or one thread of a personal chat.</summary>
public sealed record IntegrationSessionKey
{
    public required Guid TenantId { get; init; }
    public required Guid InstallationId { get; init; }
    public required string ChannelId { get; init; }
    public required string ThreadId { get; init; }
}

/// <summary>
/// Whether the request holds its session now; false when it waits for an earlier one, or when the attempt no longer holds the request's
/// inbound lease (<see cref="Lease"/>), which changes nothing. Invoked for the session's tenant.
/// </summary>
[Operation("integrations.sessions.enter", PlatformRole.Integrations)]
public sealed record EnterIntegrationSession : ITenantSystemOperation<bool>
{
    public Guid TenantId => Session.TenantId;
    public required IntegrationSessionKey Session { get; init; }
    public required Lease<Guid> Lease { get; init; }
    public required Guid AppId { get; init; }
    public required string Payload { get; init; }
}

/// <summary>
/// Ends the hold of a request's attempt on its session and hands the session to the oldest waiting request, or deletes it when none waits. A
/// session the request does not hold, or that does not exist, is not changed, and neither is any session when the attempt no longer holds the
/// request's inbound lease (<see cref="Lease"/>). Invoked for the session's tenant.
/// </summary>
[Operation("integrations.sessions.leave", PlatformRole.Integrations)]
public sealed record LeaveIntegrationSession : ITenantSystemOperation<Unit>
{
    public Guid TenantId => Session.TenantId;
    public required IntegrationSessionKey Session { get; init; }
    public required Lease<Guid> Lease { get; init; }
}

/// <summary>
/// Releases a session whose holding request no attempt or delivery will end (<see cref="ListReleasableIntegrationSessions"/>): the session
/// is handed to the oldest waiting request, or deleted when none waits. A session the request does not hold, or that does not exist, is not
/// changed. Invoked for the session's tenant.
/// </summary>
[Operation("integrations.sessions.release", PlatformRole.Integrations)]
public sealed record ReleaseIntegrationSession : ITenantSystemOperation<Unit>
{
    public Guid TenantId => Session.TenantId;
    public required IntegrationSessionKey Session { get; init; }
    public required Guid InboundId { get; init; }
}

/// <summary>A session and the request that holds it.</summary>
public sealed record HeldIntegrationSession
{
    public required IntegrationSessionKey Session { get; init; }
    public required Guid InboundId { get; init; }
}

/// <summary>
/// Up to 100 sessions to release: held by a request past <see cref="IntegrationInboundSchedule.Abandoned"/> without a delivery, or by a request
/// whose delivery failed once its run has ended or was purged with its conversation. Invoked unbound.
/// </summary>
[Operation("integrations.sessions.list_releasable", PlatformRole.Integrations)]
public sealed record ListReleasableIntegrationSessions : IInstallationOperation<HeldIntegrationSession[]>;

/// <summary>
/// One request at a time per external session, in the order received. A request enters its session when no other request is active and no
/// earlier one waits; otherwise it waits with its request body. Leaving the session makes the oldest waiting request due for processing again,
/// which then enters. A session row exists only while a request holds it or waits in it: entering creates it, and the release that leaves it
/// without a waiting request deletes it. Each step locks the session row, so concurrent requests and the end of a delivery see each other; a
/// request arriving while the row is deleted creates it again. An attempt enters and leaves under the guard of its request's inbound lease, so
/// an attempt whose request was taken over changes no session. A request's session can differ when it is processed again, as a Teams
/// installation's setting decides how a personal chat is keyed: the request then leaves the session it waited in, whose next waiting request is
/// made due in its place when that session is free. A request whose processing ends before it enters leaves its queue the same way
/// (<see cref="EndInboundRequest"/>). The relay ends a delivery and releases its session in one transaction, except a failed delivery whose run
/// has not ended: the next request could not start a run in the same conversation, so the session is released once the run ended or was
/// purged with its conversation.
/// </summary>
public sealed class IntegrationSessionHandlers(CorfedoDbContext db, LeaseOperations leases, TimeProvider time)
    : IOperationHandler<EnterIntegrationSession, bool>, IOperationHandler<LeaveIntegrationSession, Unit>,
        IOperationHandler<ReleaseIntegrationSession, Unit>, IOperationHandler<ListReleasableIntegrationSessions, HeldIntegrationSession[]>
{
    public async ValueTask<bool> Handle(EnterIntegrationSession request, CancellationToken cancellationToken)
    {
        var (session, inboundId) = (request.Session, request.Lease.Key);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = time.GetUtcNow();
        // Sessions are locked in the order of their keys, so requests moving between two sessions in opposite directions do not deadlock.
        var hint = await IntegrationSessionLocks.WaitedAsync(db, inboundId, cancellationToken);
        var sourceFirst = hint is not null && IntegrationSessionLocks.Order(hint, session) < 0;
        var waited = sourceFirst ? await IntegrationSessionLocks.LockWaitedAsync(db, inboundId, cancellationToken) : null;
        var active = await IntegrationSessionLocks.CreateLockedAsync(db, session, now, cancellationToken);
        // The session the request waited in is locked before its queue changes.
        if (!sourceFirst) waited = await IntegrationSessionLocks.LockWaitedAsync(db, inboundId, cancellationToken);
        // Only the attempt that holds the request's lease changes its sessions; its lease is guarded after the sessions are locked, in the
        // order a session's handover locks the lease of its next request.
        if (!await IntegrationSessionLocks.HeldAsync(db, leases, request.Lease, cancellationToken)) return false;
        if (active == inboundId)
        {
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        var left = waited is null || waited.Session == session ? null : waited;
        var first = await IntegrationSessionLocks.FirstWaitingAsync(db, session, cancellationToken);
        var enters = active is null && (first is null || first == inboundId);
        // An entering request's body returns from the queue to its record, so a repeated attempt of its processing finds it.
        if (enters)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE channels.integration_sessions SET "ActiveInboundId" = {inboundId}, "ActivatedAt" = {now}
                WHERE "InstallationId" = {session.InstallationId} AND "ExternalChannelId" = {session.ChannelId} AND "ExternalThreadId" = {session.ThreadId};
                UPDATE channels.integration_inbound_records i SET "Payload" = r."Payload" FROM channels.integration_session_requests r
                WHERE r."InboundId" = {inboundId} AND i."InboundId" = r."InboundId";
                DELETE FROM channels.integration_session_requests WHERE "InboundId" = {inboundId}
                """, cancellationToken);
        else
            // A request that waited in another session keeps its place in time and waits here.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO channels.integration_session_requests
                    ("InboundId", "TenantId", "InstallationId", "ExternalChannelId", "ExternalThreadId", "AppId", "Payload", "ReceivedAt")
                VALUES ({inboundId}, {session.TenantId}, {session.InstallationId}, {session.ChannelId}, {session.ThreadId}, {request.AppId},
                    {request.Payload}, {now})
                ON CONFLICT ("InboundId") DO UPDATE SET "ExternalChannelId" = excluded."ExternalChannelId", "ExternalThreadId" = excluded."ExternalThreadId"
                """, cancellationToken);
        if (left is not null) await IntegrationSessionLocks.FreeUnheldAsync(db, leases, left, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return enters;
    }

    // The lease is guarded after the session lock, as entering does.
    public async ValueTask<Unit> Handle(LeaveIntegrationSession request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await IntegrationSessionLocks.LockHeldAsync(db, request.Session, request.Lease.Key, cancellationToken)
            && await IntegrationSessionLocks.HeldAsync(db, leases, request.Lease, cancellationToken))
            await IntegrationSessionLocks.HandOverAsync(db, leases, request.Session, cancellationToken);
        return default;
    }

    public async ValueTask<Unit> Handle(ReleaseIntegrationSession request, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        if (await IntegrationSessionLocks.LockHeldAsync(db, request.Session, request.InboundId, cancellationToken))
            await IntegrationSessionLocks.HandOverAsync(db, leases, request.Session, cancellationToken);
        return default;
    }

    public async ValueTask<HeldIntegrationSession[]> Handle(ListReleasableIntegrationSessions request, CancellationToken cancellationToken)
    {
        var cutoff = time.GetUtcNow() - IntegrationInboundSchedule.Abandoned;
        var deliveries = db.AcrossTenants(db.IntegrationDeliveries);
        var runs = db.AcrossTenants(db.AgentRuns);
        var stale = await db.AcrossTenants(db.IntegrationSessions).AsNoTracking()
            .Where(x => x.ActiveInboundId != null && (x.ActivatedAt < cutoff && !deliveries.Any(delivery => delivery.InboundId == x.ActiveInboundId)
                || deliveries.Any(delivery => delivery.InboundId == x.ActiveInboundId && delivery.State == IntegrationDeliveryState.Failed
                    && !runs.Any(run => run.Id == delivery.RunId && run.Outcome == null))))
            .Take(100).ToListAsync(cancellationToken);
        return [.. stale.Select(x => new HeldIntegrationSession
        {
            Session = new() { TenantId = x.TenantId, InstallationId = x.InstallationId, ChannelId = x.ExternalChannelId, ThreadId = x.ExternalThreadId },
            InboundId = x.ActiveInboundId!.Value
        })];
    }
}

/// <summary>
/// The session row lock, the handover to the oldest waiting request and the deletion of a session nobody holds or waits in, shared by session
/// changes in the caller's transaction. Every insert into a session's queue happens under its row lock, so a session found without a waiting
/// request under the lock can be deleted. The statements bound each row by its session or request, for bound and unbound callers.
/// </summary>
public static class IntegrationSessionLocks
{
    // Leaves the session free and hands it to its oldest waiting request, or deletes it when nobody waits; it commits the transaction, whose
    // commit wakes the integrations processes.
    public static async Task HandOverAsync(CorfedoDbContext db, LeaseOperations leases, IntegrationSessionKey session, CancellationToken cancellationToken)
    {
        await FreeAsync(db, leases, session, cancellationToken);
        await db.Database.CommitTransactionAsync(cancellationToken);
    }

    // Frees the locked session in the caller's transaction: the oldest waiting request is made due again, and its processing enters the session;
    // a session nobody waits in is deleted.
    public static async Task FreeAsync(CorfedoDbContext db, LeaseOperations leases, IntegrationSessionKey session, CancellationToken cancellationToken)
    {
        if (await FirstWaitingAsync(db, session, cancellationToken) is { } next)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE channels.integration_sessions SET "ActiveInboundId" = NULL, "ActivatedAt" = NULL
                WHERE "InstallationId" = {session.InstallationId} AND "ExternalChannelId" = {session.ChannelId} AND "ExternalThreadId" = {session.ThreadId}
                """, cancellationToken);
            await leases.ScheduleAsync(db.Database.WorkTransaction(), IntegrationInboundLeases.Source, next, Due.Now, cancellationToken: cancellationToken);
        }
        else
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM channels.integration_sessions
                WHERE "InstallationId" = {session.InstallationId} AND "ExternalChannelId" = {session.ChannelId} AND "ExternalThreadId" = {session.ThreadId}
                """, cancellationToken);
    }

    // Frees a locked session no request holds; a held one is left to its holder, whose release frees it.
    public static async Task FreeUnheldAsync(CorfedoDbContext db, LeaseOperations leases, LockedSession session, CancellationToken cancellationToken)
    {
        if (session.Active is null) await FreeAsync(db, leases, session.Session, cancellationToken);
    }

    // Takes a request whose processing ended out of the queue of the locked session it waits in, so it does not hold up the requests after
    // it: a session no request holds is handed to its next waiting request or deleted.
    public static async Task LeaveQueueAsync(CorfedoDbContext db, LeaseOperations leases, LockedSession waited, Guid inboundId, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM channels.integration_session_requests WHERE "InboundId" = {inboundId}
            """, cancellationToken);
        await FreeUnheldAsync(db, leases, waited, cancellationToken);
    }

    // Keeps a request whose processing ended waiting in the locked session. The end of its lease cleared its due time, so a request that is
    // the first of a session no request holds, as after a handover during its processing, is made due again.
    public static async Task KeepWaitingAsync(CorfedoDbContext db, LeaseOperations leases, LockedSession waited, Guid inboundId, CancellationToken cancellationToken)
    {
        if (waited.Active is null && await FirstWaitingAsync(db, waited.Session, cancellationToken) == inboundId)
            await leases.ScheduleAsync(db.Database.WorkTransaction(), IntegrationInboundLeases.Source, inboundId, Due.Now, cancellationToken: cancellationToken);
    }

    // Whether the attempt still holds its request's inbound lease, which the guard locks until the transaction ends.
    public static async Task<bool> HeldAsync(CorfedoDbContext db, LeaseOperations leases, Lease<Guid> lease, CancellationToken cancellationToken)
    {
        try
        {
            await leases.GuardAsync(lease, db.Database.WorkTransaction(), cancellationToken);
            return true;
        }
        catch (LeaseLostException) { return false; }
    }

    // The session's oldest waiting request.
    public static async Task<Guid?> FirstWaitingAsync(CorfedoDbContext db, IntegrationSessionKey session, CancellationToken cancellationToken) =>
        (await db.Database.SqlQuery<Guid>($"""
            SELECT "InboundId" AS "Value" FROM channels.integration_session_requests
            WHERE "InstallationId" = {session.InstallationId} AND "ExternalChannelId" = {session.ChannelId} AND "ExternalThreadId" = {session.ThreadId}
            ORDER BY "ReceivedAt", "InboundId" LIMIT 1
            """).ToListAsync(cancellationToken)) is [var first] ? first : null;

    // The session a request waits in; null when it waits in none.
    public static async Task<IntegrationSessionKey?> WaitedAsync(CorfedoDbContext db, Guid inboundId, CancellationToken cancellationToken) =>
        await db.InScope(db.IntegrationSessionRequests).AsNoTracking().Where(x => x.InboundId == inboundId)
            .Select(x => new IntegrationSessionKey
            {
                TenantId = x.TenantId, InstallationId = x.InstallationId, ChannelId = x.ExternalChannelId, ThreadId = x.ExternalThreadId
            }).SingleOrDefaultAsync(cancellationToken);

    // Creates the session on first use or locks the existing one, in one statement; returns the request that holds it. A row deleted while
    // this waits for its lock is created again.
    public static async Task<Guid?> CreateLockedAsync(CorfedoDbContext db, IntegrationSessionKey session, DateTimeOffset now, CancellationToken cancellationToken) =>
        (await db.Database.SqlQuery<Guid?>($"""
            INSERT INTO channels.integration_sessions ("TenantId", "InstallationId", "ExternalChannelId", "ExternalThreadId", "CreatedAt")
            VALUES ({session.TenantId}, {session.InstallationId}, {session.ChannelId}, {session.ThreadId}, {now})
            ON CONFLICT ("InstallationId", "ExternalChannelId", "ExternalThreadId") DO UPDATE SET "ActiveInboundId" = integration_sessions."ActiveInboundId"
            RETURNING "ActiveInboundId" AS "Value"
            """).ToListAsync(cancellationToken)).Single();

    /// <summary>A locked session and the request that holds it; null when it is free.</summary>
    public sealed record LockedSession
    {
        public required IntegrationSessionKey Session { get; init; }
        public required Guid? Active { get; init; }
    }

    // Locks an existing session; null when it does not exist.
    public static async Task<LockedSession?> LockAsync(CorfedoDbContext db, IntegrationSessionKey session, CancellationToken cancellationToken) =>
        (await db.Database.SqlQuery<Guid?>($"""
            SELECT "ActiveInboundId" AS "Value" FROM channels.integration_sessions
            WHERE "InstallationId" = {session.InstallationId} AND "ExternalChannelId" = {session.ChannelId} AND "ExternalThreadId" = {session.ThreadId}
            FOR UPDATE
            """).ToListAsync(cancellationToken)) is [var active] ? new() { Session = session, Active = active } : null;

    // Locks the session the request waits in; null when it waits in none. Moving a request out of a session takes that session's lock, so the
    // request is read again under the lock, and followed when another attempt of its processing moved it meanwhile.
    public static async Task<LockedSession?> LockWaitedAsync(CorfedoDbContext db, Guid inboundId, CancellationToken cancellationToken)
    {
        for (var waited = await WaitedAsync(db, inboundId, cancellationToken); waited is not null;)
        {
            var locked = await LockAsync(db, waited, cancellationToken);
            var again = await WaitedAsync(db, inboundId, cancellationToken);
            if (locked is not null && again == waited) return locked;
            waited = again;
        }
        return null;
    }

    // The order in which one transaction locks two sessions.
    public static int Order(IntegrationSessionKey a, IntegrationSessionKey b) =>
        a.InstallationId.CompareTo(b.InstallationId) is var installation and not 0 ? installation
        : string.CompareOrdinal(a.ChannelId, b.ChannelId) is var channel and not 0 ? channel : string.CompareOrdinal(a.ThreadId, b.ThreadId);

    // Locks the session when the request holds it; false when another request holds it, it is free or it does not exist, which locks nothing.
    public static async Task<bool> LockHeldAsync(CorfedoDbContext db, IntegrationSessionKey session, Guid inboundId, CancellationToken cancellationToken) =>
        (await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM channels.integration_sessions
            WHERE "InstallationId" = {session.InstallationId} AND "ExternalChannelId" = {session.ChannelId} AND "ExternalThreadId" = {session.ThreadId}
                AND "ActiveInboundId" = {inboundId}
            FOR UPDATE
            """).ToListAsync(cancellationToken)).Count == 1;
}
