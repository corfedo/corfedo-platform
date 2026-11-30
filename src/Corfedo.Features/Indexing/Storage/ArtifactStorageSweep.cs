using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Features.Repositories;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Features.Indexing.Claims;

namespace Corfedo.Features.Indexing.Storage;

/// <summary>Measured bytes of the artifact namespace; see <see cref="EngineArtifactNamespace"/>.</summary>
[Operation("indexing.storage.record_usage", PlatformRole.Control)]
public sealed record RecordArtifactUsage : IInstallationOperation<bool>
{
    public required ArtifactNamespaceUsage Usage { get; init; }
}
[Operation("indexing.storage.list_reclaimable", PlatformRole.Control)]
public sealed record ListReclaimableAttempts : IInstallationOperation<ReclaimableAttempt[]>;
[Operation("indexing.storage.begin_reclaim", PlatformRole.Control)]
public sealed record BeginAttemptReclaim : ITenantSystemOperation<bool> { public Guid TenantId => Attempt.TenantId; public required ReclaimableAttempt Attempt { get; init; } }
[Operation("indexing.storage.complete_reclaim", PlatformRole.Control)]
public sealed record CompleteAttemptReclaim : ITenantSystemOperation<bool>
{
    public Guid TenantId => Attempt.TenantId;
    public required ReclaimableAttempt Attempt { get; init; }
    public required long RemainingBytes { get; init; }
}
[Operation("indexing.storage.list_expired_orphans", PlatformRole.Control)]
public sealed record ListExpiredOrphans : IInstallationOperation<string[]>;
[Operation("indexing.storage.remove_orphan", PlatformRole.Control)]
public sealed record RemoveStorageOrphan : IInstallationOperation<bool>
{
    public required string Key { get; init; }
    public required long RemainingBytes { get; init; }
}

public sealed record ReclaimableAttempt
{
    public Guid TenantId { get; init; }
    public long RepositoryId { get; init; }
    public Guid BuildId { get; init; }
    public int AttemptNumber { get; init; }
    public string OutputKeyPrefix { get; init; } = "";
}

/// <summary>
/// Raises attempt charges to their measured bytes, returns reclaimed prefixes with late bytes to reclaiming, and records
/// bytes that belong to no attempt. Measurement never lowers a charge; only completed reclamation does.
/// </summary>
public sealed class RecordArtifactUsageHandler(CorfedoDbContext db) : IOperationHandler<RecordArtifactUsage, bool>
{
    public async ValueTask<bool> Handle(RecordArtifactUsage request, CancellationToken cancellationToken)
    {
        var keys = request.Usage.Prefixes.Keys.ToArray();
        var bytes = keys.Select(x => request.Usage.Prefixes[x]).ToArray();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Reviewed cross-tenant accounting: rows match the output prefix each attempt recorded at reservation.
        var raised = await db.AcrossTenants(db.IndexBuildAttempts.FromSqlInterpolated($"""
            SELECT a.* FROM indexing.build_attempts a JOIN unnest({keys}::text[], {bytes}::bigint[]) AS m(prefix, bytes) ON a."OutputKeyPrefix" = m.prefix
            WHERE a."StorageChargeBytes" < m.bytes ORDER BY a."BuildId", a."AttemptNumber" FOR UPDATE OF a
            """)).ToArrayAsync(cancellationToken);
        var known = (await db.AcrossTenants(db.IndexBuildAttempts).AsNoTracking()
            .Where(x => keys.Contains(x.OutputKeyPrefix)).Select(x => x.OutputKeyPrefix).ToArrayAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
        var capacity = await db.CompletionCapacities.FromSqlRaw("SELECT * FROM indexing.completion_capacity WHERE \"Id\" = 1 FOR UPDATE").SingleAsync(cancellationToken);
        var now = await BuildCompletions.NowAsync(db, cancellationToken);
        long delta = 0;
        foreach (var attempt in raised)
        {
            var measured = request.Usage.Prefixes[attempt.OutputKeyPrefix];
            delta = checked(delta + measured - attempt.StorageChargeBytes);
            attempt.StorageChargeBytes = measured;
            // Late bytes under a reclaimed prefix are deleted again.
            if (attempt.StorageState == AttemptStorageState.Reclaimed) attempt.StorageState = AttemptStorageState.Reclaiming;
        }
        var outside = request.Usage.Prefixes.Where(x => !known.Contains(x.Key)).Concat(request.Usage.Outside)
            .ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        var orphans = await db.StorageOrphans.ToDictionaryAsync(x => x.Key, StringComparer.Ordinal, cancellationToken);
        foreach (var (key, size) in outside)
        {
            if (orphans.TryGetValue(key, out var orphan)) { orphan.Bytes = size; orphan.LastObservedAt = now; }
            else db.StorageOrphans.Add(new() { Key = key, Bytes = size, FirstObservedAt = now, LastObservedAt = now });
        }
        db.StorageOrphans.RemoveRange(orphans.Values.Where(x => !outside.ContainsKey(x.Key)));
        var unattributed = outside.Values.Aggregate(0L, (sum, size) => checked(sum + size));
        capacity.ChargeBytes = checked(capacity.ChargeBytes + delta + unattributed - capacity.UnattributedBytes);
        capacity.UnattributedBytes = unattributed;
        // A sweep runs only over the installation's active storage identity, which configuration activates with the limits.
        if (capacity.ConfiguredAt is not null) capacity.MeasuredAt = now;
        await db.SaveChangesAsync(cancellationToken); await transaction.CommitAsync(cancellationToken);
        return true;
    }
}

public sealed class ListReclaimableAttemptsHandler(CorfedoDbContext db, EngineIndexingOptions options) : IOperationHandler<ListReclaimableAttempts, ReclaimableAttempt[]>
{
    public async ValueTask<ReclaimableAttempt[]> Handle(ListReclaimableAttempts request, CancellationToken cancellationToken)
    {
        var now = await BuildCompletions.NowAsync(db, cancellationToken);
        var cutoff = now - options.ReclaimGrace;
        // Reviewed bounded cross-tenant scan; each reclamation relocks and rechecks under the repository's locks.
        return await db.Database.SqlQueryRaw<ReclaimableAttempt>($"""
            SELECT a."TenantId", a."RepositoryId", a."BuildId", a."AttemptNumber", a."OutputKeyPrefix" FROM indexing.build_attempts a
            WHERE a."StorageState" = 1 OR (a."StorageState" = 0 AND {ArtifactReachability.Unreachable})
            ORDER BY a."StorageState" DESC, a."CompletedAt", a."BuildId", a."AttemptNumber" LIMIT 100
            """, new NpgsqlParameter("cutoff", cutoff)).ToArrayAsync(cancellationToken);
    }
}

/// <summary>Moves an unreachable attempt to <see cref="AttemptStorageState.Reclaiming"/>, which no reference can reverse.</summary>
public sealed class BeginAttemptReclaimHandler(CorfedoDbContext db, EngineIndexingOptions options) : IOperationHandler<BeginAttemptReclaim, bool>
{
    public async ValueTask<bool> Handle(BeginAttemptReclaim request, CancellationToken cancellationToken)
    {
        var candidate = request.Attempt;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Placement, publication and projection changes take the repository lock, so the recheck below is current.
        await TenantAccessLock.AcquireSharedAsync(db, candidate.TenantId, cancellationToken);
        await RepositoryLock.AcquireAsync(db, candidate.TenantId, candidate.RepositoryId, cancellationToken);
        await BuildClaims.LockBuildAsync(db, new() { TenantId = candidate.TenantId, RepositoryId = candidate.RepositoryId, BuildId = candidate.BuildId }, cancellationToken);
        var attempt = await BuildCompletions.LockAsync(db, candidate.BuildId, candidate.AttemptNumber, cancellationToken);
        if (attempt is null || attempt.OutputKeyPrefix != candidate.OutputKeyPrefix) return false;
        if (attempt.StorageState == AttemptStorageState.Reclaiming) return true;
        if (attempt.StorageState != AttemptStorageState.Retained) return false;
        var cutoff = await BuildCompletions.NowAsync(db, cancellationToken) - options.ReclaimGrace;
        var unreachable = await db.Database.SqlQueryRaw<bool>($"""
            SELECT EXISTS (SELECT 1 FROM indexing.build_attempts a WHERE a."BuildId" = @build
              AND a."AttemptNumber" = @attempt AND {ArtifactReachability.Unreachable}) AS "Value"
            """, new NpgsqlParameter("build", attempt.BuildId), new NpgsqlParameter("attempt", attempt.AttemptNumber),
            new NpgsqlParameter("cutoff", cutoff)).SingleAsync(cancellationToken);
        if (!unreachable) return false;
        attempt.StorageState = AttemptStorageState.Reclaiming;
        await db.SaveChangesAsync(cancellationToken); await transaction.CommitAsync(cancellationToken);
        return true;
    }
}

/// <summary>Records what remained after deleting a reclaiming prefix; the charge is released only when nothing remains.</summary>
public sealed class CompleteAttemptReclaimHandler(CorfedoDbContext db) : IOperationHandler<CompleteAttemptReclaim, bool>
{
    public async ValueTask<bool> Handle(CompleteAttemptReclaim request, CancellationToken cancellationToken)
    {
        if (request.RemainingBytes < 0) throw new OperationFailure(FailureCode.InvalidArgument, "Remaining bytes cannot be negative.");
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var attempt = await BuildCompletions.LockAsync(db, request.Attempt.BuildId, request.Attempt.AttemptNumber, cancellationToken);
        if (attempt is not { StorageState: AttemptStorageState.Reclaiming } || attempt.OutputKeyPrefix != request.Attempt.OutputKeyPrefix) return false;
        var capacity = await db.CompletionCapacities.FromSqlRaw("SELECT * FROM indexing.completion_capacity WHERE \"Id\" = 1 FOR UPDATE").SingleAsync(cancellationToken);
        var charge = request.RemainingBytes == 0 ? 0 : Math.Max(attempt.StorageChargeBytes, request.RemainingBytes);
        capacity.ChargeBytes = checked(capacity.ChargeBytes + charge - attempt.StorageChargeBytes);
        attempt.StorageChargeBytes = charge;
        if (charge == 0) attempt.StorageState = AttemptStorageState.Reclaimed;
        await db.SaveChangesAsync(cancellationToken); await transaction.CommitAsync(cancellationToken);
        return charge == 0;
    }
}

public sealed class ListExpiredOrphansHandler(CorfedoDbContext db, EngineIndexingOptions options) : IOperationHandler<ListExpiredOrphans, string[]>
{
    public async ValueTask<string[]> Handle(ListExpiredOrphans request, CancellationToken cancellationToken)
    {
        var cutoff = await BuildCompletions.NowAsync(db, cancellationToken) - options.OrphanGrace;
        return await db.StorageOrphans.AsNoTracking().Where(x => x.FirstObservedAt <= cutoff).OrderBy(x => x.FirstObservedAt)
            .Select(x => x.Key).Take(100).ToArrayAsync(cancellationToken);
    }
}

public sealed class RemoveStorageOrphanHandler(CorfedoDbContext db) : IOperationHandler<RemoveStorageOrphan, bool>
{
    public async ValueTask<bool> Handle(RemoveStorageOrphan request, CancellationToken cancellationToken)
    {
        if (request.RemainingBytes < 0) throw new OperationFailure(FailureCode.InvalidArgument, "Remaining bytes cannot be negative.");
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var capacity = await db.CompletionCapacities.FromSqlRaw("SELECT * FROM indexing.completion_capacity WHERE \"Id\" = 1 FOR UPDATE").SingleAsync(cancellationToken);
        var orphan = await db.StorageOrphans.SingleOrDefaultAsync(x => x.Key == request.Key, cancellationToken);
        if (orphan is null) return false;
        capacity.ChargeBytes = checked(capacity.ChargeBytes + request.RemainingBytes - orphan.Bytes);
        capacity.UnattributedBytes = checked(capacity.UnattributedBytes + request.RemainingBytes - orphan.Bytes);
        if (request.RemainingBytes == 0) db.StorageOrphans.Remove(orphan); else orphan.Bytes = request.RemainingBytes;
        await db.SaveChangesAsync(cancellationToken); await transaction.CommitAsync(cancellationToken);
        return request.RemainingBytes == 0;
    }
}

/// <summary>
/// The SQL predicate for an attempt alias <c>a</c> whose prefix may be reclaimed. Running, reserved and completing
/// attempts are reachable. A build reference protects only the build's accepted attempt: its active repository's
/// publication target, serving or retained build, a desired placement or an unapplied dependency projection. Other terminal
/// attempts become reclaimable after the grace period.
/// </summary>
internal static class ArtifactReachability
{
    // Parameter @cutoff: terminal attempts that are not accepted wait until their completion is at least this old.
    public const string Unreachable = """
        (a."State" NOT IN (0,5,7) AND (a."State" = 1 OR a."CompletedAt" <= @cutoff)
          AND NOT (a."State" = 1 AND (
            EXISTS (SELECT 1 FROM serving.repository_publications p JOIN catalog.repositories r
                ON r."TenantId" = p."TenantId" AND r."RepositoryId" = p."RepositoryId"
              WHERE p."TenantId" = a."TenantId" AND p."RepositoryId" = a."RepositoryId" AND r."Lifecycle" = 0
                AND a."BuildId" IN (p."TargetBuildId", p."ServingBuildId", p."RetainedBuildId"))
            OR EXISTS (SELECT 1 FROM serving.desired_placements d WHERE d."TenantId" = a."TenantId" AND d."BuildId" = a."BuildId")
            OR EXISTS (SELECT 1 FROM intelligence.dependency_projections j JOIN catalog.repositories r
                ON r."TenantId" = j."TenantId" AND r."RepositoryId" = j."RepositoryId"
              WHERE j."TenantId" = a."TenantId" AND j."RepositoryId" = a."RepositoryId" AND j."DesiredBuildId" = a."BuildId"
                AND j."ProcessingState" <> 1 AND r."Lifecycle" = 0))))
        """;
}
