using System.Security.Cryptography;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Fleet.Nodes;
using Corfedo.Features.Repositories;
using Corfedo.Features.Sources.Connections;
using Corfedo.Features.Sources.Forge;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Persistence.Storage;
using Corfedo.Runtime.Security;
using Google.Protobuf.WellKnownTypes;
using Corfedo.Contracts.Repositories;
using Corfedo.Features.Repositories.Catalogue;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Corfedo.Features.Engine;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Work;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Features.Indexing.Requests;

namespace Corfedo.Features.Indexing.Claims;

[Operation("indexing.builds.claim", PlatformRole.Control)]
public sealed record ClaimEngineBuild : IInstallationOperation<ClaimBuildsResponse>
{
    public required EngineCaller Caller { get; init; }
    public required ClaimBuildsRequest Input { get; init; }
}
public sealed record BuildCandidate
{
    public required Guid TenantId { get; init; }
    public required long RepositoryId { get; init; }
    public required Guid BuildId { get; init; }
}
[Operation("indexing.builds.select_candidates", PlatformRole.Control)]
public sealed record SelectBuildCandidates : IInstallationOperation<BuildCandidate[]>
{
    public required EngineCaller Caller { get; init; }
    public required ClaimBuildsRequest Input { get; init; }
}
[Operation("indexing.build_claims.reserve", PlatformRole.Control)]
public sealed record ReserveBuildClaim : ITenantSystemOperation<PreparedBuildClaim?>
{
    public Guid TenantId => Candidate.TenantId;
    public required EngineCaller Caller { get; init; }
    public required BuildCandidate Candidate { get; init; }
    public required ClaimBuildsRequest Input { get; init; }
}
public sealed record PreparedBuildClaim
{
    public required BuildCandidate Candidate { get; init; }
    public required int AttemptNumber { get; init; }
    public required long RepositoryRevision { get; init; }
    public required Guid ConnectionId { get; init; }
    public required long ConnectionRevision { get; init; }
    public required ForgeProvider Provider { get; init; }
    public required ForgeCredentialKind Kind { get; init; }
    public required string Origin { get; init; }
    public required string ExternalRepositoryId { get; init; }
    public string? ExternalGlobalId { get; init; }
    public required string RepositoryName { get; init; }
    public required ForgeCredential Credential { get; init; }
    /// <summary>The admission budget of the connection's scope, without a reserve.</summary>
    public required ForgeBudget Budget { get; init; }
    public override string ToString() => "PreparedBuildClaim { [redacted] }";
}
[Operation("indexing.build_claims.commit", PlatformRole.Control)]
public sealed record CommitBuildClaim : ITenantSystemOperation<BuildAssignment?>
{
    public Guid TenantId => Prepared.Candidate.TenantId;
    public required EngineCaller Caller { get; init; }
    public required ClaimBuildsRequest Input { get; init; }
    public required PreparedBuildClaim Prepared { get; init; }
    public required ForgeCloneAccess Access { get; init; }
    public IReadOnlyList<ForgeLimitObservation> Limits { get; init; } = [];
    public override string ToString() => "CommitBuildClaim { [redacted] }";
}

public sealed class ClaimEngineBuildHandler(OperationInvoker destination, ForgeAdapters adapters, ILogger<ClaimEngineBuildHandler> logger) : IOperationHandler<ClaimEngineBuild, ClaimBuildsResponse>
{
    public async ValueTask<ClaimBuildsResponse> Handle(ClaimEngineBuild request, CancellationToken cancellationToken)
    {
        var candidates = await destination.InvokeSystemAsync(new SelectBuildCandidates { Caller = request.Caller, Input = request.Input }, cancellationToken: cancellationToken);
        foreach (var candidate in candidates)
        {
            var prepared = await destination.InvokeSystemAsync(new ReserveBuildClaim { Caller = request.Caller, Candidate = candidate, Input = request.Input }, cancellationToken);
            if (prepared is null) continue;
            ForgeCloneAccess access;
            using var limits = ForgeLimitScope.Begin(prepared.Budget);
            try { access = await adapters.Get(prepared.Provider, prepared.Kind).IssueCloneAccessAsync(prepared.Origin, prepared.Credential,
                new() { ExternalRepositoryId = prepared.ExternalRepositoryId, ExternalGlobalId = prepared.ExternalGlobalId, Name = prepared.RepositoryName }, cancellationToken); }
            catch (ForgeBudgetRefusal refusal)
            {
                logger.CloneAccessRefused(candidate.BuildId, refusal.Until);
                await destination.InvokeSystemAsync(new DeferBuildClaim { Prepared = prepared, RefusedUntil = refusal.Until, Limits = limits.Observations }, cancellationToken);
                continue;
            }
            catch (Exception error) when (error is OperationFailure or ForgeFailure)
            {
                var failure = error as ForgeFailure;
                logger.CloneAccessUnavailable(candidate.BuildId, failure?.Failure.Code ?? ((OperationFailure)error).Code, failure?.Category);
                await destination.InvokeSystemAsync(new DeferBuildClaim { Prepared = prepared, Failure = failure?.Category, Limits = limits.Observations }, cancellationToken);
                continue;
            }
            var assignment = await destination.InvokeSystemAsync(new CommitBuildClaim { Caller = request.Caller, Input = request.Input, Prepared = prepared, Access = access,
                Limits = limits.Observations }, cancellationToken);
            if (assignment is not null) return new() { Assignments = { assignment }, RetryAfterMs = 100 };
            await destination.InvokeSystemAsync(new DeferBuildClaim { Prepared = prepared }, cancellationToken);
        }
        return new() { RetryAfterMs = 5000 };
    }
}

public sealed class SelectBuildCandidatesHandler(CorfedoDbContext db, EngineIndexingOptions options, EngineArtifactStorageOptions artifacts)
    : IOperationHandler<SelectBuildCandidates, BuildCandidate[]>
{
    public async ValueTask<BuildCandidate[]> Handle(SelectBuildCandidates request, CancellationToken cancellationToken)
    {
        var incarnation = EngineNodes.Incarnation(request.Input.Node);
        var node = await db.EngineNodes.AsNoTracking().SingleOrDefaultAsync(x => x.NodeId == request.Input.Node.NodeId, cancellationToken);
        var now = await BuildCompletions.NowAsync(db, cancellationToken);
        if (!BuildClaims.IndexerMatches(node, incarnation, now) || request.Input.AvailableSlots == 0
            || request.Input.AvailableSlots > node!.Slots || !node.StorageBackends.Contains(artifacts.Backend)) return [];
        EngineNodeFences.RequireBound(request.Caller, node!, now);
        // Reviewed cross-tenant candidate scan; each mutation binds ownership read here.
        var window = await (from build in db.AcrossTenants(db.IndexBuilds).AsNoTracking()
            join repository in db.AcrossTenants(db.Repositories)
                on new { build.TenantId, build.RepositoryId } equals new { repository.TenantId, repository.RepositoryId }
            join tenant in db.AcrossTenants(db.Tenants) on build.TenantId equals tenant.TenantId
            where tenant.State == TenantState.Active && build.State == IndexBuildState.Pending && build.DueAt <= now && repository.Lifecycle == RepositoryLifecycle.Active && repository.IndexingEnabled
                && build.Generation == repository.DesiredGeneration
                && build.CapturedSettings.MaxPartitionBytes <= node.MaximumBuildMemoryBytes && build.AttemptsUsed < options.MaximumAttempts
                && build.ArtifactFormat == node.ArtifactFormat && build.OutputRevision == node.OutputRevision
                && (from link in db.AcrossTenants(db.RepositoryConnections)
                    join connection in db.AcrossTenants(db.ForgeConnections)
                        on new { link.TenantId, link.ForgeConnectionId } equals new { connection.TenantId, connection.ForgeConnectionId }
                    where link.TenantId == repository.TenantId && link.RepositoryId == repository.RepositoryId && link.Eligible && connection.Enabled
                        && connection.Provider == repository.Provider && connection.ForgeOrigin == repository.ForgeOrigin select link).Any()
            let rebuild = build.Origin == IndexBuildOrigin.InputsChanged
            let claimableAt = build.DueAt > build.RequestedAt ? build.DueAt!.Value : build.RequestedAt
            orderby rebuild, claimableAt, build.BuildId
            select new WindowBuild { Candidate = new() { TenantId = build.TenantId, RepositoryId = build.RepositoryId, BuildId = build.BuildId },
                Rebuild = rebuild, ClaimableAt = claimableAt,
                PreferredCache = db.AcrossTenants(db.IndexBuildAttempts)
                    .Where(x => x.TenantId == build.TenantId && x.RepositoryId == build.RepositoryId && x.State == IndexAttemptState.Accepted)
                    .OrderByDescending(x => x.CompletedAt).Select(x => x.CacheId).FirstOrDefault() }).Take(8).ToArrayAsync(cancellationToken);
        return await PreferAsync(node, window, now, cancellationToken);
    }

    private sealed record WindowBuild
    {
        public required BuildCandidate Candidate { get; init; }
        // Rebuilds after input changes come after every other build.
        public required bool Rebuild { get; init; }
        public required DateTimeOffset ClaimableAt { get; init; }
        public required Guid? PreferredCache { get; init; }
    }

    /// <summary>
    /// Orders the window for the claiming indexer, within each class (other builds, then rebuilds after input changes), by repository cache
    /// affinity: builds its cache built last; then builds
    /// without a preferred cache, whose preferred cache has no live indexer at the claimer's output revision (the window's builds target
    /// it), or whose affinity window has passed; then builds whose
    /// preferred cache's live indexers have no free slots. A build whose preferred cache has a live indexer with free slots is
    /// skipped until the affinity window has passed since it became claimable. Ties keep the window order.
    /// </summary>
    private async Task<BuildCandidate[]> PreferAsync(EngineNode claimer, WindowBuild[] window, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var others = window.Select(x => x.PreferredCache).OfType<Guid>().Where(x => x != claimer.CacheId).Distinct().ToArray();
        if (others.Length == 0)
            return [.. window.OrderBy(x => x.Rebuild).ThenBy(x => x.PreferredCache is { } cache && cache == claimer.CacheId ? 0 : 1).Select(x => x.Candidate)];
        // Reviewed cross-tenant slot count, as for the claimer's own slots; no tenant data leaves this operation.
        var nodes = await db.EngineNodes.AsNoTracking()
            .Where(x => x.CacheId != null && others.Contains(x.CacheId.Value) && x.Role == EngineNodeRole.Indexer && x.State == EngineNodeState.Active
                && x.LastHeartbeatAt > now.AddSeconds(-30) && x.OutputRevision == claimer.OutputRevision)
            .Select(x => new { Node = x, Occupied = db.AcrossTenants(db.IndexBuildAttempts)
                .Count(a => a.WorkerId == x.NodeId && a.WorkerIncarnation == x.Incarnation
                    && (a.State == IndexAttemptState.Reserved || a.State == IndexAttemptState.Running)) })
            .ToArrayAsync(cancellationToken);
        var live = nodes.Where(x => EngineCompatibility.Indexes(x.Node)).GroupBy(x => x.Node.CacheId!.Value)
            .ToDictionary(x => x.Key, x => x.Any(n => n.Occupied < n.Node.Slots));
        int? Group(WindowBuild build)
        {
            if (build.PreferredCache is not { } cache) return 1;
            if (cache == claimer.CacheId) return 0;
            if (!live.TryGetValue(cache, out var free) || build.ClaimableAt + options.AffinityWindow <= now) return 1;
            return free ? null : 2;
        }
        return [.. window.Select(x => (Build: x, Group: Group(x))).Where(x => x.Group is not null).OrderBy(x => x.Build.Rebuild).ThenBy(x => x.Group)
            .Select(x => x.Build.Candidate)];
    }
}

/// <summary>
/// Reserves a selected build for an indexer under its node, tenant, repository and build locks: claims the build lease for the indexer's
/// incarnation in the same transaction, numbers the attempt with the claim's epoch, and reserves completion capacity and an indexer slot.
/// Nothing is reserved until this process has verified the shared storage against the installation's active storage identity.
/// </summary>
public sealed class ReserveBuildClaimHandler(CorfedoDbContext db, SecretStorage secrets, ForgeAdapters adapters, AuditLog audit,
    EngineIndexingOptions options, EngineArtifactStorage storage, SharedStorageBinding binding, BuildClaimLeases leases)
    : IOperationHandler<ReserveBuildClaim, PreparedBuildClaim?>
{
    public async ValueTask<PreparedBuildClaim?> Handle(ReserveBuildClaim request, CancellationToken cancellationToken)
    {
        var candidate = request.Candidate; var input = request.Input;
        var incarnation = EngineNodes.Incarnation(input.Node);
        if (!await binding.ReadyAsync(cancellationToken)) return null;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await EngineNodes.LockAsync(db, input.Node.NodeId, cancellationToken);
        var node = await db.EngineNodes.SingleOrDefaultAsync(x => x.NodeId == input.Node.NodeId, cancellationToken);
        if (node is null || input.AvailableSlots == 0 || input.AvailableSlots > node.Slots
            || !node.StorageBackends.Contains(storage.Options.Backend)) return null;
        await TenantAccessLock.AcquireSharedAsync(db, candidate.TenantId, cancellationToken);
        if (!await BuildClaims.TenantActiveAsync(db, cancellationToken)) return null;
        // Acquire earlier authority first. Busy repositories/builds are skipped without minting credentials.
        var repository = await db.Repositories.FromSqlInterpolated($"""
            SELECT * FROM catalog.repositories WHERE "TenantId" = {candidate.TenantId}
              AND "RepositoryId" = {candidate.RepositoryId} FOR UPDATE SKIP LOCKED
            """).SingleOrDefaultAsync(cancellationToken);
        if (repository is null) return null;
        var build = await db.IndexBuilds.FromSqlInterpolated($"""
            SELECT * FROM indexing.builds WHERE "TenantId" = {candidate.TenantId}
              AND "RepositoryId" = {candidate.RepositoryId} AND "BuildId" = {candidate.BuildId}
              AND "State" = 0 FOR UPDATE SKIP LOCKED
            """).SingleOrDefaultAsync(cancellationToken);
        if (!BuildClaims.Eligible(repository, build) || build!.AttemptsUsed >= options.MaximumAttempts
            || build.CapturedSettings.MaxPartitionBytes > node.MaximumBuildMemoryBytes || build.ArtifactFormat != node.ArtifactFormat
            || build.OutputRevision != node.OutputRevision) return null;
        var connection = await BuildRequests.ConnectionAsync(db, repository, cancellationToken);
        if (connection is null) return null;
        var budget = await ForgeThrottles.BudgetAsync(db, connection.BudgetScope, 0, DateTimeOffset.UtcNow, cancellationToken);
        var credential = await ForgeCredentialReader.ReadAsync(secrets, adapters.Get(connection.Provider, connection.CredentialKind), connection, cancellationToken);
        var attempt = new IndexBuildAttempt { TenantId = build.TenantId, RepositoryId = build.RepositoryId, BuildId = build.BuildId,
            State = IndexAttemptState.Reserved, WorkerId = node.NodeId, WorkerIncarnation = incarnation, CacheId = node.CacheId,
            OutputBackend = storage.Options.Backend };
        if (!await CompletionAdmission.ReserveAsync(db, attempt, storage.MaximumBuildBytes, cancellationToken)) return null;
        // Capacity is the last lock. Indexer and occupied-slot checks share database time after every wait.
        var now = await BuildCompletions.NowAsync(db, cancellationToken);
        if (!BuildClaims.IndexerMatches(node, incarnation, now)) return null;
        EngineNodeFences.RequireBound(request.Caller, node!, now);
        var occupied = await BuildClaims.OccupiedSlotsAsync(db, node.NodeId, incarnation, cancellationToken);
        if (occupied >= node.Slots) return null;
        // The rest of the indexer is reserved for other builds: its rebuild attempts after input changes stay at or below the share.
        if (build.Origin == IndexBuildOrigin.InputsChanged
            && await BuildClaims.OccupiedRebuildSlotsAsync(db, node.NodeId, incarnation, cancellationToken) >= BuildClaims.RebuildShare(node.Slots)) return null;
        // The build row is already locked by this transaction, which the claim's own lock does not skip; a build not yet due is not claimed.
        if (await leases.ClaimAsync(db, build.BuildId, incarnation, cancellationToken) is not { } lease) return null;
        // The claim advanced the epoch, the attempt's number, in the database.
        await db.Entry(build).ReloadAsync(cancellationToken);
        attempt.AttemptNumber = checked((int)lease.Epoch); attempt.CreatedAt = now;
        attempt.OutputKeyPrefix = $"attempts/{build.TenantId:D}/{build.RepositoryId}/{build.BuildId:D}/{attempt.AttemptNumber}/{Guid.NewGuid():N}";
        build.State = IndexBuildState.Running;
        db.IndexBuildAttempts.Add(attempt);
        await BuildAudit.AppendEngineAsync(db, audit, build, attempt.WorkerId, BuildAudit.Attempt(AuditActions.AttemptReserved, build, repository, attempt.AttemptNumber, now), cancellationToken);
        await db.SaveChangesAsync(cancellationToken); await transaction.CommitAsync(cancellationToken);
        return new() { Candidate = candidate, AttemptNumber = attempt.AttemptNumber,
            RepositoryRevision = repository.Revision, ConnectionId = connection.ForgeConnectionId, ConnectionRevision = connection.Revision,
            Provider = connection.Provider, Kind = connection.CredentialKind, Origin = connection.ForgeOrigin, ExternalRepositoryId = repository.ExternalRepositoryId,
            ExternalGlobalId = repository.ExternalGlobalId, RepositoryName = repository.CurrentName, Credential = credential, Budget = budget };
    }
}

/// <summary>
/// Assigns a reserved attempt once clone access was issued: the final write guards the build lease, so a reservation whose lease expired or
/// was taken over is never assigned, and the assignment returns the guarded expiry. Upload authority is granted only while this process's
/// shared storage holds the installation's active storage identity.
/// </summary>
public sealed class CommitBuildClaimHandler(CorfedoDbContext db, SecretStorage secrets, AuditLog audit, PlatformEvents events, BuildClaimLeases leases,
    SharedStorageBinding binding) : IOperationHandler<CommitBuildClaim, BuildAssignment?>
{
    public async ValueTask<BuildAssignment?> Handle(CommitBuildClaim request, CancellationToken cancellationToken)
    {
        var prepared = request.Prepared; var candidate = prepared.Candidate; var input = request.Input;
        var incarnation = EngineNodes.Incarnation(input.Node);
        if (!await binding.ReadyAsync(cancellationToken)) return null;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await EngineNodes.LockAsync(db, input.Node.NodeId, cancellationToken);
        var node = await db.EngineNodes.SingleOrDefaultAsync(x => x.NodeId == input.Node.NodeId, cancellationToken);
        await TenantAccessLock.AcquireSharedAsync(db, candidate.TenantId, cancellationToken);
        var repository = await RepositoryLock.AcquireAsync(db, candidate.TenantId, candidate.RepositoryId, cancellationToken);
        var build = await BuildClaims.LockBuildAsync(db, candidate, cancellationToken);
        var attempt = await BuildCompletions.LockAsync(db, candidate.BuildId, prepared.AttemptNumber, cancellationToken);
        var now = await BuildCompletions.NowAsync(db, cancellationToken);
        if (!BuildClaims.ReservationMatches(attempt, prepared) || attempt!.WorkerId != input.Node.NodeId || attempt.WorkerIncarnation != incarnation
            || !BuildClaims.IndexerMatches(node, incarnation, now)
            || input.AvailableSlots == 0 || input.AvailableSlots > node!.Slots || !node.StorageBackends.Contains(attempt.OutputBackend)
            || !await BuildClaims.TenantActiveAsync(db, cancellationToken)
            || !BuildClaims.Current(repository, build) || build!.CurrentAttemptNumber != attempt.AttemptNumber
            || repository!.Revision != prepared.RepositoryRevision
            || build.CapturedSettings.MaxPartitionBytes > node.MaximumBuildMemoryBytes || build.ArtifactFormat != node.ArtifactFormat
            || build.OutputRevision != node.OutputRevision) return null;
        EngineNodeFences.RequireBound(request.Caller, node!, now);
        // This attempt already occupies a slot and owns its completion/storage reservation.
        if (await BuildClaims.OccupiedSlotsAsync(db, node.NodeId, incarnation, cancellationToken) > node.Slots) return null;
        var connection = await BuildRequests.ConnectionAsync(db, repository, cancellationToken);
        if (connection?.ForgeConnectionId != prepared.ConnectionId || connection.Revision != prepared.ConnectionRevision) return null;
        var access = request.Access;
        if (access.Repository.Disabled || access.Repository.ExternalRepositoryId != repository.ExternalRepositoryId
            || !access.Acceptable(now, TimeSpan.FromSeconds(30))) return null;
        if (repository.CurrentName != access.Repository.Name || repository.CloneUrl != access.Repository.CloneUrl)
        {
            if (repository.CurrentName != access.Repository.Name)
            {
                // A rename advances the catalogue, whose lock comes before the final lease fence.
                await RepositoryCatalogue.RepositoryChangedAsync(db, events, repository.TenantId, repository.RepositoryId, RepositoryCatalogueChanges.Name,
                    cancellationToken);
                now = await BuildCompletions.NowAsync(db, cancellationToken);
            }
            repository.CurrentName = access.Repository.Name; repository.CloneUrl = access.Repository.CloneUrl;
            repository.Revision = checked(repository.Revision + 1);
        }
        repository.ExternalGlobalId = access.Repository.ExternalGlobalId;
        attempt.State = IndexAttemptState.Running; attempt.AssignedAt = now;
        build.AttemptsUsed++;
        await BuildAudit.AppendEngineAsync(db, audit, build, attempt.WorkerId, BuildAudit.Attempt(AuditActions.AttemptClaimed, build, repository, attempt.AttemptNumber, now), cancellationToken);
        var fingerprintKey = await BuildClaims.FingerprintKeyAsync(db, secrets, build.TenantId, cancellationToken);
        // Recheck the original reservation and then guard its lease at the final write; a paused minting owner cannot grant an expired attempt.
        if (await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE indexing.build_attempts SET "State" = "State"
            WHERE "TenantId" = {candidate.TenantId} AND "RepositoryId" = {candidate.RepositoryId}
              AND "BuildId" = {candidate.BuildId} AND "AttemptNumber" = {attempt.AttemptNumber}
              AND "State" = 7 AND "AssignedAt" IS NULL AND "CompletionCapacityHeld"
              AND EXISTS (SELECT 1 FROM serving.engine_nodes n
                WHERE n."NodeId" = {node.NodeId} AND (n."RevokedBefore" IS NULL OR n."RevokedBefore" <= {request.Caller.NotBefore}))
              AND {request.Caller.NotAfter} > clock_timestamp()
              AND {node.LastHeartbeatAt} > clock_timestamp() - interval '30 seconds'
              AND ({access.Credential?.ExpiresAt == null} OR {access.Credential?.ExpiresAt.GetValueOrDefault()} > clock_timestamp() + interval '30 seconds')
            """, cancellationToken) != 1) return null;
        var lease = leases.Lease(build.BuildId, incarnation, attempt.AttemptNumber);
        if (!await leases.GuardAsync(db, lease, cancellationToken)) return null;
        await db.SaveChangesAsync(cancellationToken);
        // The connection row is written last, after the catalogue lock that a repository rename takes.
        await ForgeThrottles.RecordAsync(db, prepared.ConnectionId, request.Limits, cancellationToken);
        await ForgeHealth.RecordAsync(db, prepared.ConnectionId, null, now, cancellationToken);
        var leaseExpires = await BuildClaimLeases.ExpiresAtAsync(db, build.BuildId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var clone = new CloneConfiguration { Url = access.Repository.CloneUrl, FetchRef = build.RefSelector };
        if (access.Credential is { } credential)
        {
            clone.Credential = new() { HttpBasic = new() { Username = credential.Username, Password = credential.Password } };
            if (credential.ExpiresAt is { } expires) clone.Credential.ExpiresAt = Timestamp.FromDateTimeOffset(expires);
        }
        return new() { Content = new() { TenantId = EngineGuid.ToBytes(build.TenantId), RepositoryId = (ulong)build.RepositoryId,
                Build = new() { BuildId = EngineGuid.ToBytes(build.BuildId), Attempt = (uint)attempt.AttemptNumber }, SourceRevision = build.PinnedCommit },
            Lease = new() { ExpiresAt = Timestamp.FromDateTimeOffset(leaseExpires) }, CloneConfiguration = clone,
            MaxOutputBytes = checked((ulong)attempt.MaximumOutputBytes), Policy = BuildClaims.Policy(build.CapturedSettings), RepositoryName = build.RepositoryName,
            OutputBackend = attempt.OutputBackend, OutputKeyPrefix = attempt.OutputKeyPrefix,
            CredentialFingerprintKey = Google.Protobuf.ByteString.CopyFrom(fingerprintKey) };
    }
}

public static class BuildClaims
{
    public static Task<bool> TenantActiveAsync(CorfedoDbContext db, CancellationToken cancellationToken) =>
        db.Tenants.AnyAsync(x => x.State == TenantState.Active, cancellationToken);
    public static bool Eligible(Repository? repository, IndexBuild? build) => repository is { Lifecycle: RepositoryLifecycle.Active, IndexingEnabled: true }
        && build is { State: IndexBuildState.Pending } && build.Generation == repository.DesiredGeneration;
    public static bool Current(Repository? repository, IndexBuild? build) => repository is { Lifecycle: RepositoryLifecycle.Active, IndexingEnabled: true }
        && build is { State: IndexBuildState.Running } && build.Generation == repository.DesiredGeneration;
    public static bool ReservationMatches(IndexBuildAttempt? attempt, PreparedBuildClaim prepared) =>
        attempt is { State: IndexAttemptState.Reserved, AssignedAt: null, CompletionCapacityHeld: true }
        && attempt.AttemptNumber == prepared.AttemptNumber;
    // Reviewed cross-tenant count under the worker's node lock; no tenant data leaves this operation.
    // An attempt occupies its slot until it ends or its expired lease is settled.
    public static Task<int> OccupiedSlotsAsync(CorfedoDbContext db, string worker, Guid incarnation, CancellationToken ct) =>
        db.AcrossTenants(db.IndexBuildAttempts).CountAsync(x => x.WorkerId == worker
            && x.WorkerIncarnation == incarnation && (x.State == IndexAttemptState.Reserved || x.State == IndexAttemptState.Running), ct);
    /// <summary>The slots of an indexer that rebuilds after input changes may hold: half, at least one.</summary>
    public static int RebuildShare(int slots) => Math.Max(1, slots / 2);
    // Reviewed cross-tenant count under the worker's node lock, as for every occupied slot; no tenant data leaves this operation.
    public static Task<int> OccupiedRebuildSlotsAsync(CorfedoDbContext db, string worker, Guid incarnation, CancellationToken ct) =>
        (from attempt in db.AcrossTenants(db.IndexBuildAttempts)
         join build in db.AcrossTenants(db.IndexBuilds) on attempt.BuildId equals build.BuildId
         where attempt.WorkerId == worker && attempt.WorkerIncarnation == incarnation
             && (attempt.State == IndexAttemptState.Reserved || attempt.State == IndexAttemptState.Running)
             && build.Origin == IndexBuildOrigin.InputsChanged
         select attempt).CountAsync(ct);
    /// <summary>
    /// The registered, live incarnation of an active indexer. Its capabilities are those it registered: a registered incarnation cannot
    /// change them, so a claim does not repeat them.
    /// </summary>
    public static bool IndexerMatches(EngineNode? node, Guid incarnation, DateTimeOffset now) =>
        node is { State: EngineNodeState.Active, Role: EngineNodeRole.Indexer } && EngineCompatibility.Indexes(node) && node.Incarnation == incarnation
        && node.LastHeartbeatAt > now.AddSeconds(-30) && node.MaximumBuildMemoryBytes > 0;
    public static Task<IndexBuild?> LockBuildAsync(CorfedoDbContext db, BuildCandidate candidate, CancellationToken cancellationToken) =>
        db.IndexBuilds.FromSqlInterpolated($"SELECT * FROM indexing.builds WHERE \"TenantId\" = {candidate.TenantId} AND \"RepositoryId\" = {candidate.RepositoryId} AND \"BuildId\" = {candidate.BuildId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
    /// <summary>The extraction policy an assignment sends: every value comes from the build's captured settings.</summary>
    public static ExtractionPolicy Policy(CapturedIndexingSettings settings) => new() { BaseExcludes = { settings.BaseExcludes }, StoredPatterns = { settings.StoredPatterns }, ExcludeOverrides = { settings.ExcludeOverrides },
        IncludeOverrides = { settings.IncludeOverrides }, MaxFileBytes = (ulong)settings.MaxFileBytes, MaxPartitionBytes = (ulong)settings.MaxPartitionBytes,
        IdentifierBudgetPerModule = (uint)settings.IdentifierBudgetPerModule, ImportBudgetPerModule = (uint)settings.ImportBudgetPerModule,
        DependenciesEnabled = settings.DependenciesEnabled, IncludeDependencyFiles = settings.IncludeDependencyFiles,
        MaxDependencyFileBytes = (ulong)settings.MaxDependencyFileBytes, MaskCredentials = settings.MaskCredentials,
        DenseMinFileBytes = (ulong)settings.DenseMinFileBytes, DenseLongLineBytes = (ulong)settings.DenseLongLineBytes,
        DenseLongLinePercent = (uint)settings.DenseLongLinePercent, DenseEncodedPercent = (uint)settings.DenseEncodedPercent };
    public const string FingerprintKeyPurpose = "credentials.fingerprint";
    /// <summary>
    /// Reads the workspace's credential fingerprint key, creating it with the workspace's first build claim in the caller's transaction.
    /// Concurrent first claims serialize on a transaction lock of the tenant and purpose, so one key is created.
    /// </summary>
    public static async Task<byte[]> FingerprintKeyAsync(CorfedoDbContext db, SecretStorage secrets, Guid tenantId, CancellationToken cancellationToken)
    {
        var key = await db.CredentialFingerprintKeys.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId, cancellationToken);
        if (key is null)
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({FingerprintKeyPurpose + ":" + tenantId.ToString("N")}, 0))", cancellationToken);
            key = await db.CredentialFingerprintKeys.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId, cancellationToken);
            if (key is null)
            {
                var value = RandomNumberGenerator.GetBytes(32);
                db.CredentialFingerprintKeys.Add(new() { TenantId = tenantId,
                    SecretId = secrets.AddTenant(tenantId, FingerprintKeyPurpose, value), CreatedAt = DateTimeOffset.UtcNow });
                return value;
            }
        }
        return await secrets.ReadTenantAsync(key.SecretId, FingerprintKeyPurpose, cancellationToken);
    }
}

[Operation("indexing.build_claims.defer", PlatformRole.Control)]
public sealed record DeferBuildClaim : ITenantSystemOperation<bool>
{
    public Guid TenantId => Prepared.Candidate.TenantId;
    public required PreparedBuildClaim Prepared { get; init; }
    /// <summary>The forge failure that prevented clone access, recorded as the connection's health.</summary>
    public ForgeErrorCategory? Failure { get; init; }
    /// <summary>The budget refused clone access until this time: the build waits until then without using an attempt.</summary>
    public DateTimeOffset? RefusedUntil { get; init; }
    public IReadOnlyList<ForgeLimitObservation> Limits { get; init; } = [];
    public override string ToString() => "DeferBuildClaim { [redacted] }";
}

/// <summary>
/// Gives an unassigned reservation back: the attempt is revoked, or expired when its lease was already lost, and its completion capacity is
/// released. The build lease ends, and a build that stays pending is due again after the forge budget's delay or 30 seconds.
/// </summary>
public sealed class DeferBuildClaimHandler(CorfedoDbContext db, EngineIndexingOptions options, AuditLog audit, BuildClaimLeases leases)
    : IOperationHandler<DeferBuildClaim, bool>
{
    public async ValueTask<bool> Handle(DeferBuildClaim request, CancellationToken cancellationToken)
    {
        var prepared = request.Prepared; var candidate = prepared.Candidate;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireSharedAsync(db, candidate.TenantId, cancellationToken);
        var repository = await RepositoryLock.AcquireAsync(db, candidate.TenantId, candidate.RepositoryId, cancellationToken);
        var build = await BuildClaims.LockBuildAsync(db, candidate, cancellationToken);
        var attempt = await BuildCompletions.LockAsync(db, candidate.BuildId, prepared.AttemptNumber, cancellationToken);
        if (build is null || !BuildClaims.ReservationMatches(attempt, prepared)) return false;
        await CompletionAdmission.LockAsync(db, cancellationToken);
        var now = await BuildCompletions.NowAsync(db, cancellationToken);
        var held = await leases.EndAsync(db, leases.Lease(build.BuildId, attempt!.WorkerIncarnation, attempt.AttemptNumber), cancellationToken);
        attempt.State = held ? IndexAttemptState.Revoked : IndexAttemptState.Expired;
        attempt.CompletedAt = now;
        await CompletionAdmission.ReleaseAsync(db, attempt, null, cancellationToken);
        // The response's own limits are recorded, so the next claim's budget refuses what they exhaust or block.
        await ForgeThrottles.RecordAsync(db, prepared.ConnectionId, request.Limits, cancellationToken);
        if (build.State == IndexBuildState.Running && build.CurrentAttemptNumber == attempt.AttemptNumber)
        {
            // Reservation numbers are never reused. A rate limit or a budget refusal says nothing about the build, so only other
            // failures count.
            if (request.Failure != ForgeErrorCategory.RateLimited && request.RefusedUntil is null) build.AttemptsUsed++;
            build.State = !BuildClaims.Current(repository, build) ? IndexBuildState.Superseded
                : build.AttemptsUsed >= options.MaximumAttempts ? IndexBuildState.Failed : IndexBuildState.Pending;
            var delay = request.RefusedUntil is { } until ? until - now : TimeSpan.FromSeconds(30);
            await leases.ScheduleAsync(db, build.BuildId, build.State == IndexBuildState.Pending ? Due.After(delay > TimeSpan.Zero ? delay : TimeSpan.Zero) : Due.None,
                cancellationToken);
        }
        await BuildAudit.AppendEngineAsync(db, audit, build, attempt.WorkerId, BuildAudit.Attempt(AuditActions.ReservationReleased, build, repository, attempt.AttemptNumber, now), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        if (request.Failure is { } failure) await ForgeHealth.RecordAsync(db, prepared.ConnectionId, failure, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}

internal static partial class BuildClaimLog
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Clone access for build {BuildId} waits for the forge rate limit until {Until}; releasing the unused reservation.")]
    internal static partial void CloneAccessRefused(this ILogger logger, Guid buildId, DateTimeOffset until);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Clone access for build {BuildId} is unavailable ({Code}, {Category}); releasing the unused reservation.")]
    internal static partial void CloneAccessUnavailable(this ILogger logger, Guid buildId, FailureCode code, ForgeErrorCategory? category);
}
