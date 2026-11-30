using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Integrations;
using Microsoft.EntityFrameworkCore;

namespace Corfedo.Channel.Integrations.Slack.SocketMode;

/// <summary>A slot of an app that this process holds, at the generation of its claim.</summary>
public sealed record SlackSocketSlotLease
{
    public required Guid AppId { get; init; }
    public required int Slot { get; init; }
    public required long Generation { get; init; }
}

/// <summary>The lease of a Socket Mode connection is no longer held, or its app no longer accepts the connection's requests.</summary>
public sealed class SlackSocketLeaseLost(string message) : Exception(message);

/// <summary>
/// PostgreSQL leases on the Socket Mode slots of apps, timed by the database clock. A claim takes the lowest free or expired slot below the
/// slot count; a renewal and a release apply only to the owner's generation, so an owner that lost its lease to a takeover changes nothing.
/// </summary>
public static class SlackSocketLeases
{
    public static async Task<SlackSocketSlotLease?> ClaimAsync(CorfedoDbContext db, Guid appId, int slots, Guid owner, TimeSpan duration,
        CancellationToken cancellationToken)
    {
        if (slots is < 1 or > SlackSocketLease.MaximumSlots) throw new ArgumentOutOfRangeException(nameof(slots));
        // Two owners may pick the same free slot; the conflict update admits only one of them, and the other claims again later.
        var claimed = await db.SlackSocketLeases.FromSqlInterpolated($"""
            WITH free AS (
                SELECT slot FROM generate_series(0, {slots - 1}) AS slot
                WHERE NOT EXISTS (SELECT 1 FROM channels.slack_socket_leases l WHERE l."AppId" = {appId} AND l."Slot" = slot AND l."ExpiresAt" > clock_timestamp())
                ORDER BY slot LIMIT 1)
            INSERT INTO channels.slack_socket_leases AS l ("AppId", "Slot", "OwnerId", "Generation", "ExpiresAt")
            SELECT {appId}, slot, {owner}, 1, clock_timestamp() + make_interval(secs => {duration.TotalSeconds}) FROM free
            ON CONFLICT ("AppId", "Slot") DO UPDATE SET "OwnerId" = excluded."OwnerId", "Generation" = l."Generation" + 1, "ExpiresAt" = excluded."ExpiresAt"
                WHERE l."ExpiresAt" <= clock_timestamp()
            RETURNING l.*
            """).IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).AsNoTracking().ToListAsync(cancellationToken);
        return claimed is [var lease] ? new() { AppId = lease.AppId, Slot = lease.Slot, Generation = lease.Generation } : null;
    }

    /// <summary>Whether the owner still held the lease, which then lasts <paramref name="duration"/> from now.</summary>
    public static async Task<bool> RenewAsync(CorfedoDbContext db, SlackSocketSlotLease lease, Guid owner, TimeSpan duration,
        CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE channels.slack_socket_leases SET "ExpiresAt" = clock_timestamp() + make_interval(secs => {duration.TotalSeconds})
            WHERE "AppId" = {lease.AppId} AND "Slot" = {lease.Slot} AND "OwnerId" = {owner} AND "Generation" = {lease.Generation}
                AND "ExpiresAt" > clock_timestamp()
            """, cancellationToken) == 1;

    public static async Task ReleaseAsync(CorfedoDbContext db, SlackSocketSlotLease lease, Guid owner, CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM channels.slack_socket_leases
            WHERE "AppId" = {lease.AppId} AND "Slot" = {lease.Slot} AND "OwnerId" = {owner} AND "Generation" = {lease.Generation}
            """, cancellationToken);

    /// <summary>
    /// In the caller's transaction: requires that the owner holds the lease and that its app is ready with the app-level token the connection
    /// was opened with. Both rows stay share-locked until the transaction ends, so neither a takeover nor a change of the app commits before
    /// it.
    /// </summary>
    public static async Task RequireAsync(CorfedoDbContext db, SlackSocketSlotLease lease, Guid owner, Guid appTokenSecretId,
        CancellationToken cancellationToken)
    {
        var held = await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM channels.slack_socket_leases l JOIN channels.slack_apps a ON a."AppId" = l."AppId"
                JOIN channels.integration_apps g ON g."AppId" = l."AppId"
            WHERE l."AppId" = {lease.AppId} AND l."Slot" = {lease.Slot} AND l."OwnerId" = {owner} AND l."Generation" = {lease.Generation}
                AND l."ExpiresAt" > clock_timestamp() AND g."State" = {(int)IntegrationAppState.Ready} AND a."AppTokenSecretId" = {appTokenSecretId}
            FOR SHARE OF l, a, g
            """).ToListAsync(cancellationToken);
        if (held.Count == 0) throw new SlackSocketLeaseLost($"Slot {lease.Slot} of app {lease.AppId} is no longer held for this connection.");
    }

}

/// <summary>Claims the lowest free or expired Socket Mode slot of the app below the slot count (<see cref="SlackSocketLeases.ClaimAsync"/>). Invoked unbound.</summary>
[Operation("integrations.slack_socket_slots.claim", PlatformRole.Integrations)]
public sealed record ClaimSlackSocketSlot : IInstallationOperation<SlackSocketSlotLease?>
{
    public required Guid AppId { get; init; }
    public required int Slots { get; init; }
    public required Guid Owner { get; init; }
    public required TimeSpan Duration { get; init; }
}

/// <summary>Whether the owner still held the slot's lease, which then lasts the duration from now. Invoked unbound.</summary>
[Operation("integrations.slack_socket_slots.renew", PlatformRole.Integrations)]
public sealed record RenewSlackSocketSlot : IInstallationOperation<bool>
{
    public required SlackSocketSlotLease Lease { get; init; }
    public required Guid Owner { get; init; }
    public required TimeSpan Duration { get; init; }
}

/// <summary>Releases the slot's lease held at the owner's generation. Invoked unbound.</summary>
[Operation("integrations.slack_socket_slots.release", PlatformRole.Integrations)]
public sealed record ReleaseSlackSocketSlot : IInstallationOperation<Unit>
{
    public required SlackSocketSlotLease Lease { get; init; }
    public required Guid Owner { get; init; }
}

public sealed class SlackSocketSlotHandlers(CorfedoDbContext db)
    : IOperationHandler<ClaimSlackSocketSlot, SlackSocketSlotLease?>, IOperationHandler<RenewSlackSocketSlot, bool>, IOperationHandler<ReleaseSlackSocketSlot, Unit>
{
    public async ValueTask<SlackSocketSlotLease?> Handle(ClaimSlackSocketSlot request, CancellationToken cancellationToken) =>
        await SlackSocketLeases.ClaimAsync(db, request.AppId, request.Slots, request.Owner, request.Duration, cancellationToken);

    public async ValueTask<bool> Handle(RenewSlackSocketSlot request, CancellationToken cancellationToken) =>
        await SlackSocketLeases.RenewAsync(db, request.Lease, request.Owner, request.Duration, cancellationToken);

    public async ValueTask<Unit> Handle(ReleaseSlackSocketSlot request, CancellationToken cancellationToken)
    {
        await SlackSocketLeases.ReleaseAsync(db, request.Lease, request.Owner, cancellationToken);
        return default;
    }
}
