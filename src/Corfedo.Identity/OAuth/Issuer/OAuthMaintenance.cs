using Corfedo.Identity.OAuth.ClientMetadata;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.OAuth;
using Corfedo.Runtime.Audit;
using Corfedo.Identity.ClientConnections;
using Corfedo.Runtime.Execution;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenIddict.Abstractions;
using OpenIddict.EntityFrameworkCore.Models;
using static OpenIddict.Abstractions.OpenIddictConstants;
using Corfedo.Runtime.Hosting;

namespace Corfedo.Identity.OAuth.Issuer;

/// <summary>Test-owned synchronization after candidate discovery; production registers none.</summary>
public interface IOAuthMaintenanceObserver
{
    ValueTask CandidatesSelectedAsync(bool orphanPass, IReadOnlyList<Guid> connections);
}

public sealed record OAuthMaintenanceResult
{
    public int Expired { get; init; }
    public int Orphaned { get; init; }
    public long Pruned { get; init; }
    public int AssertionsRemoved { get; init; }
    public int DpopProofsRemoved { get; init; }
    public int RequestsRemoved { get; init; }
    public int ClientsRetired { get; init; }
    public bool Complete { get; init; }
    /// <summary>Another run held the installation's maintenance lock, so this one changed nothing.</summary>
    public bool Skipped { get; init; }
}

/// <summary>
/// Bounded lifecycle maintenance: product expiry through the framework lifecycle, framework pruning past the retention
/// threshold, cleanup of expired replay records and cached authorization requests, and retirement of unused metadata document
/// clients (cached requests alone do not keep a client). Safe to run on several issuer replicas: one run at a time holds the
/// installation's maintenance lock (<see cref="LockKey"/>) and a run that finds it held skips, because the framework prunes in
/// repeatable-read batches that fail when two runs delete the same rows. Expiry also serializes on each connection's authorization
/// lock, deletion is idempotent, and every run is capped by batches and a time budget.
/// </summary>
public sealed class OAuthMaintenance(CorfedoDbContext db, ClientConnectionRevocation revocation, IOpenIddictAuthorizationManager authorizations,
    IOpenIddictTokenManager tokens, OAuthSettings settings, OAuthMaintenanceOptions maintenance, ClientMetadataOptions clientMetadata,
    TimeProvider time, AuditLog audit, IOAuthMaintenanceObserver? observer = null,
    ClientMetadata.ClientMetadataMetrics? metrics = null)
{
    /// <summary>The session advisory lock key (<c>hashtextextended(LockKey, 0)</c>) a run holds on its context's connection.</summary>
    public const string LockKey = "identity.oauth-maintenance";

    public async Task<OAuthMaintenanceResult> RunAsync(CancellationToken cancellationToken)
    {
        // The context keeps this connection, which holds the session lock, for every statement of the run.
        await db.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            if (!await db.Database.SqlQuery<bool>($"""SELECT pg_try_advisory_lock(hashtextextended({LockKey}, 0)) AS "Value" """)
                .SingleAsync(cancellationToken))
                return new() { Skipped = true };
            try
            {
                return await MaintainAsync(cancellationToken);
            }
            finally
            {
                // Pooled sessions must not keep the lock after a failed or cancelled run.
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_unlock(hashtextextended({LockKey}, 0))", CancellationToken.None);
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private async Task<OAuthMaintenanceResult> MaintainAsync(CancellationToken cancellationToken)
    {
        var limits = maintenance;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(limits.RunBudget);
        try
        {
            var now = time.GetUtcNow();
            var source = AuditSource.Worker(await audit.SystemActorAsync(db, budget.Token), "oauth-maintenance");
            var expired = await ExpireAsync(source, now, limits.BatchSize, isOrphanPass: false, budget.Token);
            var orphaned = await ExpireAsync(source, now, limits.BatchSize, isOrphanPass: true, budget.Token);
            // Framework pruning joins no outer transaction here; each framework batch is its own transaction.
            var threshold = now - limits.PruneAge(settings.Human);
            var pruned = await tokens.PruneAsync(threshold, budget.Token) + await authorizations.PruneAsync(threshold, budget.Token);
            var removed = await CleanupAsync(limits.BatchSize, limits.MaximumBatchesPerRun, budget.Token);
            var proofsRemoved = await CleanupDpopAsync(limits.BatchSize, limits.MaximumBatchesPerRun, budget.Token);
            var requestsRemoved = await CleanupRequestsAsync(limits.BatchSize, limits.MaximumBatchesPerRun, budget.Token);
            var retired = await RetireClientsAsync(now - clientMetadata.Retention, limits.BatchSize, limits.MaximumBatchesPerRun, budget.Token);
            return new() { Expired = expired, Orphaned = orphaned, Pruned = pruned, AssertionsRemoved = removed,
                DpopProofsRemoved = proofsRemoved, RequestsRemoved = requestsRemoved, ClientsRetired = retired, Complete = true };
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            // The run budget elapsed at a committed batch boundary; the next run continues.
            return new() { Complete = false };
        }
    }

    /// <summary>Revokes connections past a product deadline, and human authorizations whose code response was never delivered.</summary>
    private async Task<int> ExpireAsync(AuditSource source, DateTimeOffset now, int batch, bool isOrphanPass, CancellationToken cancellationToken)
    {
        var candidates = db.ClientConnectionsInScope().AsNoTracking().Where(x => x.Kind == ClientConnectionKind.Interactive);
        candidates = isOrphanPass
            ? candidates.Where(x => x.CreatedAt < now - settings.AuthorizationCodeLifetime - TimeSpan.FromMinutes(1)
                && !db.Set<OpenIddictEntityFrameworkCoreToken<Guid>>().Any(t => t.Authorization!.Id == x.AuthorizationId
                    && (t.Type == TokenTypeIdentifiers.AccessToken || t.Type == TokenTypeIdentifiers.RefreshToken)))
            : candidates.Where(x => x.AbsoluteExpiresAt <= now || (x.AuthenticationExpiresAt != null && x.AuthenticationExpiresAt <= now)
                || (x.InactivityExpiresAt != null && x.InactivityExpiresAt <= now));
        var authorizationsValid = db.Set<OpenIddictEntityFrameworkCoreAuthorization<Guid>>().Where(a => a.Status == Statuses.Valid).Select(a => a.Id);
        var ids = await candidates.Where(x => authorizationsValid.Contains(x.AuthorizationId)).OrderBy(x => x.CreatedAt)
            .Select(x => x.ClientConnectionId).Take(batch).ToListAsync(cancellationToken);
        if (observer is not null) await observer.CandidatesSelectedAsync(isOrphanPass, ids);
        var count = 0;
        foreach (var id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var connection = await revocation.LockAsync(id, cancellationToken);
            if (connection is null) continue;
            // Discovery does not establish eligibility: refresh and code exchange may have committed while we waited.
            var currentTime = time.GetUtcNow();
            var eligible = isOrphanPass
                ? connection.CreatedAt < currentTime - settings.AuthorizationCodeLifetime - TimeSpan.FromMinutes(1)
                    && !await db.Set<OpenIddictEntityFrameworkCoreToken<Guid>>().AnyAsync(t => t.Authorization!.Id == connection.AuthorizationId
                        && (t.Type == TokenTypeIdentifiers.AccessToken || t.Type == TokenTypeIdentifiers.RefreshToken), cancellationToken)
                : connection.AbsoluteExpiresAt <= currentTime || connection.AuthenticationExpiresAt <= currentTime || connection.InactivityExpiresAt <= currentTime;
            if (eligible && await revocation.RevokeLockedAsync(connection, source, ConnectionRevocationCause.Maintenance, cancellationToken))
            {
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                count++;
            }
        }
        return count;
    }

    private async Task<int> CleanupAsync(int batch, int maximumBatches, CancellationToken cancellationToken)
    {
        var total = 0;
        for (var i = 0; i < maximumBatches; i++)
        {
            // The database clock decides acceptance and eligibility, so a removed identifier can never be accepted again.
            var removed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM oauth.client_assertion_uses WHERE ctid IN (SELECT ctid FROM oauth.client_assertion_uses WHERE "ExpiresAt" < clock_timestamp() LIMIT {batch})
                """, cancellationToken)
                + await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM oauth.authorization_interaction_uses WHERE ctid IN (
                    SELECT ctid FROM oauth.authorization_interaction_uses WHERE "ExpiresAt" < clock_timestamp() LIMIT {batch})
                """, cancellationToken);
            total += removed;
            if (removed < batch) break;
        }
        return total;
    }

    /// <summary>
    /// Deletes metadata document applications not resolved since <paramref name="threshold"/> that no authorization, token, connection or
    /// consent references, and new-client windows before the current one. A client in use is refetched at least once per maximum cache
    /// lifetime, which the retention exceeds. Rows a completing authorization holds under the registration lock are skipped, and a
    /// reference committed after selection fails the delete on its foreign key instead of losing data.
    /// </summary>
    private async Task<int> RetireClientsAsync(DateTimeOffset threshold, int batch, int maximumBatches, CancellationToken cancellationToken)
    {
        var total = 0;
        for (var i = 0; i < maximumBatches; i++)
        {
            // A retired client's cached authorization requests go with it; the locked row admits no new ones meanwhile.
            var removed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH retiring AS (SELECT a."Id" FROM oauth.applications a
                    WHERE a."ClientId" LIKE 'https://%' AND (a."Properties"::jsonb ->> 'cimd_fetched_at')::timestamptz < {threshold}
                      AND NOT EXISTS (SELECT 1 FROM oauth.authorizations x WHERE x."ApplicationId" = a."Id")
                      AND NOT EXISTS (SELECT 1 FROM oauth.tokens x WHERE x."ApplicationId" = a."Id" AND x."Type" <> {TokenTypeIdentifiers.Private.RequestToken})
                      AND NOT EXISTS (SELECT 1 FROM oauth.client_connections x WHERE x."ClientId" = a."ClientId")
                      AND NOT EXISTS (SELECT 1 FROM oauth.client_consents x WHERE x."ClientId" = a."ClientId")
                    LIMIT {batch} FOR UPDATE SKIP LOCKED),
                requests AS (DELETE FROM oauth.tokens t USING retiring r WHERE t."ApplicationId" = r."Id")
                DELETE FROM oauth.applications WHERE "Id" IN (SELECT "Id" FROM retiring)
                """, cancellationToken);
            total += removed;
            if (removed < batch) break;
        }
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM oauth.client_registration_windows WHERE "WindowStart" < date_trunc('hour', clock_timestamp())
            """, cancellationToken);
        if (metrics is not null)
        {
            metrics.Retired(total);
            metrics.Observed(await db.Database.SqlQueryRaw<long>("""
                SELECT count(*) AS "Value" FROM oauth.applications WHERE "ClientId" LIKE 'https://%'
                """).SingleAsync(cancellationToken));
        }
        return total;
    }

    // Cached authorization requests are useless once expired; framework pruning would keep them for the full prune age.
    private async Task<int> CleanupRequestsAsync(int batch, int maximumBatches, CancellationToken cancellationToken)
    {
        var total = 0;
        for (var i = 0; i < maximumBatches; i++)
        {
            var removed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM oauth.tokens WHERE "Id" IN (SELECT "Id" FROM oauth.tokens
                    WHERE "Type" = {TokenTypeIdentifiers.Private.RequestToken} AND "ExpirationDate" < clock_timestamp() LIMIT {batch} FOR UPDATE SKIP LOCKED)
                """, cancellationToken);
            total += removed;
            if (removed < batch) break;
        }
        return total;
    }

    private async Task<int> CleanupDpopAsync(int batch, int maximumBatches, CancellationToken cancellationToken)
    {
        var total = 0;
        for (var i = 0; i < maximumBatches; i++)
        {
            var removed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM oauth.dpop_proof_uses WHERE ctid IN
                    (SELECT ctid FROM oauth.dpop_proof_uses WHERE "ExpiresAt" < clock_timestamp() LIMIT {batch})
                """, cancellationToken);
            total += removed;
            if (removed < batch) break;
        }
        return total;
    }
}

/// <summary>Runs maintenance on a fixed interval in the issuer role. No scheduler dependency; a failed run is logged and retried.</summary>
public sealed class OAuthMaintenanceService(IServiceScopeFactory scopes, OAuthMaintenanceOptions maintenance, ILogger<OAuthMaintenanceService> logger) : StartedBackgroundService
{
    protected override async Task RunAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(maintenance.Interval);
        while (await WaitAsync(timer, stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                IdentityOperationScope.Begin(scope.ServiceProvider);
                var result = await scope.ServiceProvider.GetRequiredService<OAuthMaintenance>().RunAsync(stoppingToken);
                if (result.Skipped)
                {
                    logger.MaintenanceSkipped();
                    continue;
                }
                logger.MaintenanceCompleted(result.Expired, result.Orphaned, result.Pruned, result.AssertionsRemoved,
                    result.DpopProofsRemoved, result.ClientsRetired, result.Complete);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                logger.MaintenanceFailed(error);
            }
        }
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken cancellationToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}

internal static partial class OAuthMaintenanceLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "OAuth maintenance: expired {Expired}, orphaned {Orphaned}, pruned {Pruned}, assertions {Assertions}, DPoP proofs {DpopProofs}, retired clients {RetiredClients}, complete {Complete}")]
    internal static partial void MaintenanceCompleted(this ILogger logger, int expired, int orphaned, long pruned, int assertions,
        int dpopProofs, int retiredClients, bool complete);
    [LoggerMessage(Level = LogLevel.Debug, Message = "OAuth maintenance skipped: another issuer is running it.")]
    internal static partial void MaintenanceSkipped(this ILogger logger);
    [LoggerMessage(Level = LogLevel.Error, Message = "OAuth maintenance run failed.")]
    internal static partial void MaintenanceFailed(this ILogger logger, Exception error);
}
