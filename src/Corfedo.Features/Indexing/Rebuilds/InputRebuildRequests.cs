using System.Security.Cryptography;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Catalog;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Data.Entities.Identity;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Features.Engine;
using Corfedo.Features.Indexing.Artifacts;
using Corfedo.Features.Repositories;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Corfedo.Runtime.Scheduling.Events;
using Corfedo.Features.Indexing.Claims;
using Corfedo.Features.Indexing.Requests;

namespace Corfedo.Features.Indexing.Rebuilds;

public sealed record InputRebuildCandidate
{
    public required Guid TenantId { get; init; }
    public required long RepositoryId { get; init; }
}

/// <summary>
/// Repositories whose desired build no longer needs to run (the serving build has its commit and the current inputs), then, up to the admission
/// room, repositories whose build is stale (built for other inputs at the commit the repository is built for). Stale repositories are taken
/// round-robin: one per workspace per round, by repository ID, starting each round with the first workspace after <see cref="After"/>, or
/// after the workspace of the newest rebuild after input changes.
/// </summary>
[Operation("indexing.builds.scan_stale", PlatformRole.Control)]
public sealed record ScanStaleBuilds : IInstallationOperation<InputRebuildCandidate[]>
{
    /// <summary>The workspace whose successors come first in every round; by default the workspace of the newest rebuild after input changes.</summary>
    public Guid? After { get; init; }
}

public enum InputRebuildOutcome
{
    /// <summary>The repository decides neither stale nor restorable any more, or is no longer active and enabled: nothing was written.</summary>
    Unchanged,
    /// <summary>The desired build was marked unneeded because the serving build has its commit and the current inputs.</summary>
    Dropped,
    /// <summary>A rebuild at the intended build's commit was requested.</summary>
    Requested,
    /// <summary>The admission room is used up; the repository stays stale until a later scan.</summary>
    Deferred
}

/// <summary>
/// Decides one repository again with fresh inputs under its lock: drops a desired build the serving build covers, or requests a rebuild of the
/// intended build's commit when the admission room allows.
/// </summary>
[Operation("indexing.builds.request_input_rebuild", PlatformRole.Control)]
public sealed record RequestInputRebuild : ITenantSystemOperation<InputRebuildOutcome>
{
    public Guid TenantId => Candidate.TenantId;
    public required InputRebuildCandidate Candidate { get; init; }
}

public sealed class ScanStaleBuildsHandler(CorfedoDbContext db, RepositoryOptions repositories, EngineIndexingOptions options,
    EngineArtifactStorageOptions artifacts)
    : IOperationHandler<ScanStaleBuilds, InputRebuildCandidate[]>
{
    // Unneeded builds dropped per scan; dropping takes no capacity.
    private const int DropBatch = 100;

    public async ValueTask<InputRebuildCandidate[]> Handle(ScanStaleBuilds request, CancellationToken cancellationToken)
    {
        var workspaces = await BuildInputs.ActiveWorkspacesAsync(db, repositories, cancellationToken);
        if (workspaces.Count == 0) return [];
        var room = await InputRebuildAdmission.RoomAsync(db, options, artifacts, cancellationToken);
        // Reviewed cross-tenant scans; each request decides again under the repository's lock with the tenant's authority.
        var after = request.After ?? await db.Database.SqlQuery<Guid?>($"""
            SELECT "TenantId" AS "Value" FROM indexing.builds WHERE "Origin" = {(int)IndexBuildOrigin.InputsChanged} ORDER BY "RequestedAt" DESC LIMIT 1
            """).SingleOrDefaultAsync(cancellationToken);
        var rows = await db.Database.SqlQueryRaw<Row>(Scan, Parameters(workspaces, after, room, options.OutputRevision, BuildInputs.PolicyRevision))
            .ToArrayAsync(cancellationToken);
        return [.. rows.Select(x => new InputRebuildCandidate { TenantId = x.TenantId, RepositoryId = x.RepositoryId })];
    }

    /// <summary>
    /// Each scanned repository's decision at its intended commit, as <see cref="BuildCommits.Decide"/> makes it for a Control at these output
    /// and build policy revisions with this release's policy hash, for comparison in tests.
    /// </summary>
    internal static async Task<Dictionary<long, (bool Restorable, bool Stale)>> DecisionsAsync(CorfedoDbContext db, Dictionary<Guid, WorkspaceBuildInputs> workspaces,
        int outputRevision, int policyRevision, CancellationToken cancellationToken) =>
        (await db.Database.SqlQueryRaw<Decided>(Decisions, Parameters(workspaces, null, 0, outputRevision, policyRevision))
            .ToArrayAsync(cancellationToken)).ToDictionary(x => x.RepositoryId, x => (x.Restorable, x.Stale));

    private static NpgsqlParameter[] Parameters(Dictionary<Guid, WorkspaceBuildInputs> workspaces, Guid? after, int room, int outputRevision,
        int policyRevision) =>
    [
        new("tenants", workspaces.Keys.ToArray()), new("hashes", workspaces.Values.Select(x => x.Hash).ToArray()), new("policy", BuildInputs.PolicyHash),
        new("policyRevision", policyRevision), new("format", EngineCompatibility.BuildArtifactFormat), new("revision", outputRevision),
        new("after", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)after ?? DBNull.Value }, new("room", Math.Max(room, 0)), new("drops", DropBatch)
    ];

    private sealed record Row
    {
        public Guid TenantId { get; init; }
        public long RepositoryId { get; init; }
    }
    private sealed record Decided
    {
        public long RepositoryId { get; init; }
        public bool Restorable { get; init; }
        public bool Stale { get; init; }
    }

    // BuildCommits.Decide in SQL at the intended build's commit: the desired build's, or the serving build's while the desired build is
    // unneeded (BuildCommits.Intended). Rows 2-4 need nothing, row 5 is restorable and row 6 stale; row 7 (at this commit, a superseded
    // desired build at the current inputs, or an unneeded one without a serving build) waits for a change check or a manual request.
    private static readonly string Candidates = $"""
        WITH workspaces AS (SELECT * FROM unnest(@tenants::uuid[], @hashes::bytea[]) AS w("TenantId", "Hash")),
        builds AS (
            SELECT r."TenantId", r."RepositoryId", d."State",
                d."SettingsHash" = c."SettingsHash" AND d."WorkspaceInputsHash" = w."Hash"
                    AND (d."PolicyRevision" > @policyRevision OR d."PolicyRevision" = @policyRevision AND d."PolicyHash" = @policy) AND d."RepositoryName" = r."CurrentName"
                    AND d."ArtifactFormat" = @format AND d."OutputRevision" >= @revision AS "DesiredMatches",
                s."BuildId" IS NOT NULL AS "Serving", COALESCE(s."PinnedCommit" = d."PinnedCommit", false) AS "ServingAtCommit",
                COALESCE(s."SettingsHash" = c."SettingsHash" AND s."WorkspaceInputsHash" = w."Hash"
                    AND (s."PolicyRevision" > @policyRevision OR s."PolicyRevision" = @policyRevision AND s."PolicyHash" = @policy) AND s."RepositoryName" = r."CurrentName"
                    AND s."ArtifactFormat" = @format AND s."OutputRevision" >= @revision, false) AS "ServingMatches"
            FROM catalog.repositories r
            JOIN workspaces w ON w."TenantId" = r."TenantId"
            JOIN catalog.index_configuration c ON c."TenantId" = r."TenantId" AND c."RepositoryId" = r."RepositoryId"
            JOIN indexing.builds d ON d."TenantId" = r."TenantId" AND d."RepositoryId" = r."RepositoryId" AND d."Generation" = r."DesiredGeneration"
            LEFT JOIN serving.repository_publications p ON p."TenantId" = r."TenantId" AND p."RepositoryId" = r."RepositoryId"
            LEFT JOIN indexing.builds s ON s."BuildId" = p."ServingBuildId"
            WHERE r."Lifecycle" = {(int)RepositoryLifecycle.Active} AND r."IndexingEnabled" AND r."DesiredGeneration" > 0),
        decided AS (
            SELECT "TenantId", "RepositoryId", "State", "DesiredMatches", "Serving", "ServingMatches",
                "State" IN ({(int)IndexBuildState.Pending}, {(int)IndexBuildState.Running}, {(int)IndexBuildState.Failed}) AND NOT "DesiredMatches"
                    AND "ServingAtCommit" AND "ServingMatches" AS "Restorable"
            FROM builds),
        candidates AS (
            SELECT "TenantId", "RepositoryId", "Restorable",
                CASE WHEN "State" = {(int)IndexBuildState.Unneeded} THEN "Serving" AND NOT "ServingMatches"
                    ELSE NOT "DesiredMatches" AND NOT "Restorable" END AS "Stale"
            FROM decided)
        """;

    private static readonly string Decisions = $"""{Candidates} SELECT "RepositoryId", "Restorable", "Stale" FROM candidates""";

    // The candidates are materialized once; a round lists one stale repository per workspace, the workspaces after @after first. Restorable
    // repositories come before stale ones, so a deferred rebuild never stops the scan before its drops.
    private static readonly string Scan = $"""
        {Candidates},
        dropped AS (SELECT "TenantId", "RepositoryId" FROM candidates WHERE "Restorable" ORDER BY "RepositoryId" LIMIT @drops),
        rounds AS (
            SELECT "TenantId", "RepositoryId", row_number() OVER (PARTITION BY "TenantId" ORDER BY "RepositoryId") AS "Round"
            FROM candidates WHERE "Stale"),
        stale AS (
            SELECT "TenantId", "RepositoryId", row_number() OVER (ORDER BY "Round", ("TenantId" <= @after) IS TRUE, "TenantId") AS "Position"
            FROM rounds ORDER BY "Round", ("TenantId" <= @after) IS TRUE, "TenantId" LIMIT @room)
        SELECT "TenantId", "RepositoryId" FROM (
            SELECT "TenantId", "RepositoryId", 0 AS "Part", "RepositoryId" AS "Position" FROM dropped
            UNION ALL
            SELECT "TenantId", "RepositoryId", 1, "Position" FROM stale) ordered
        ORDER BY "Part", "Position"
        """;
}

public sealed class RequestInputRebuildHandler(CorfedoDbContext db, RepositoryOptions repositories, EngineIndexingOptions options,
    EngineArtifactStorageOptions artifacts, AuditLog audit, TimeProvider time, PlatformEvents events) : IOperationHandler<RequestInputRebuild, InputRebuildOutcome>
{
    public const string JobKind = "input-rebuilds";

    public async ValueTask<InputRebuildOutcome> Handle(RequestInputRebuild request, CancellationToken cancellationToken)
    {
        var candidate = request.Candidate;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await TenantAccessLock.AcquireSharedAsync(db, candidate.TenantId, cancellationToken);
        if (!await BuildClaims.TenantActiveAsync(db, cancellationToken)) return InputRebuildOutcome.Unchanged;
        var repository = await RepositoryLock.AcquireAsync(db, candidate.TenantId, candidate.RepositoryId, cancellationToken);
        if (repository is not { Lifecycle: RepositoryLifecycle.Active, IndexingEnabled: true } || repository.DesiredGeneration == 0)
            return InputRebuildOutcome.Unchanged;
        var configuration = await db.RepositoryIndexConfigurations.SingleAsync(x => x.RepositoryId == repository.RepositoryId, cancellationToken);
        var inputs = BuildInputs.For(configuration, repository.CurrentName, await BuildInputs.WorkspaceAsync(db, repositories, candidate.TenantId, cancellationToken),
            options.OutputRevision);
        var (desired, serving) = await BuildCommits.BuildsAsync(db, repository, cancellationToken);
        if (BuildCommits.Intended(desired, serving) is not { } intended) return InputRebuildOutcome.Unchanged;
        var source = AuditSource.Worker(await audit.SystemActorAsync(db, cancellationToken), JobKind, candidate.TenantId);
        switch (BuildCommits.Decide(desired, serving, intended.PinnedCommit, inputs.Hashes))
        {
            case BuildDecision.Restorable:
                await BuildCommits.CancelAsync(db, audit, source, repository, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return InputRebuildOutcome.Dropped;
            case BuildDecision.Stale or BuildDecision.Request:
                // The admission lock is the last lock taken; the room is counted and the rebuild committed while it is held.
                await InputRebuildAdmission.LockAsync(db, cancellationToken);
                if (await InputRebuildAdmission.RoomAsync(db, options, artifacts, cancellationToken) <= 0) return InputRebuildOutcome.Deferred;
                await BuildCommits.CommitAsync(db, events, audit, source, time.GetUtcNow(), new()
                {
                    Repository = repository, Configuration = configuration, Inputs = inputs, Source = new InputRebuild { Intended = intended },
                    IdempotencyKey = Key(repository.RepositoryId, repository.DesiredGeneration), Origin = IndexBuildOrigin.InputsChanged
                }, cancellationToken);
                await db.SaveChangesAsync(cancellationToken); await transaction.CommitAsync(cancellationToken);
                return InputRebuildOutcome.Requested;
            default:
                return InputRebuildOutcome.Unchanged;
        }
    }

    /// <summary>The idempotency key of the rebuild that follows the repository's desired generation.</summary>
    public static Guid Key(long repositoryId, long generation)
    {
        Span<byte> input = stackalloc byte[24];
        "rebuild\0"u8.CopyTo(input);
        BitConverter.TryWriteBytes(input[8..], repositoryId);
        BitConverter.TryWriteBytes(input[16..], generation);
        return new Guid(SHA256.HashData(input)[..16]);
    }
}

/// <summary>
/// The admission room of rebuilds after input changes: claimable <see cref="IndexBuildOrigin.InputsChanged"/> builds stay at or below the slots
/// of the live indexers that can run them, at least 1. Running rebuilds always count. A pending rebuild counts unless it is blocked: its
/// workspace is suspended, its repository is disabled or deleted, it has no eligible connection, or it needs more memory than every live
/// indexer has. A rebuild waiting for its <c>DueAt</c> counts, since it becomes claimable by itself.
/// </summary>
internal static class InputRebuildAdmission
{
    private const string LockKey = "indexing.input_rebuilds.admission";

    /// <summary>Serializes admission across Control instances until the caller's transaction ends.</summary>
    public static Task LockAsync(CorfedoDbContext db, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({LockKey}, 0))", cancellationToken);

    /// <summary>
    /// The live indexers that can run builds: they index at the builds' artifact format and output revision and write to the artifact namespace. Tenant invocations
    /// read them too, because fleet capacity holds no tenant data.
    /// </summary>
    public static async Task<EngineNode[]> LiveIndexersAsync(CorfedoDbContext db, EngineIndexingOptions options, EngineArtifactStorageOptions artifacts,
        CancellationToken cancellationToken) =>
        [.. (await LiveIndexersAtAnyRevisionAsync(db, artifacts, cancellationToken)).Where(x => x.OutputRevision == options.OutputRevision)];

    /// <summary>The live indexers that index at the builds' artifact format and write to the artifact namespace, at any output revision.</summary>
    public static async Task<EngineNode[]> LiveIndexersAtAnyRevisionAsync(CorfedoDbContext db, EngineArtifactStorageOptions artifacts,
        CancellationToken cancellationToken)
    {
        var now = await BuildCompletions.NowAsync(db, cancellationToken);
        return [.. (await db.EngineNodes.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).AsNoTracking()
                .Where(x => x.Role == EngineNodeRole.Indexer && x.State == EngineNodeState.Active && x.LastHeartbeatAt > now.AddSeconds(-30))
                .ToArrayAsync(cancellationToken))
            .Where(x => EngineCompatibility.Indexes(x) && x.ArtifactFormat == EngineCompatibility.BuildArtifactFormat && x.StorageBackends.Contains(artifacts.Backend))];
    }

    public static async Task<int> RoomAsync(CorfedoDbContext db, EngineIndexingOptions options, EngineArtifactStorageOptions artifacts,
        CancellationToken cancellationToken)
    {
        var format = EngineCompatibility.BuildArtifactFormat;
        var indexers = await LiveIndexersAsync(db, options, artifacts, cancellationToken);
        // Without a live indexer no rebuild is blocked by memory, so the room of 1 still bounds the backlog.
        var memory = indexers.Length == 0 ? decimal.MaxValue : indexers.Max(x => x.MaximumBuildMemoryBytes);
        // Reviewed cross-tenant count; no tenant data leaves this method. The connection condition is the claim's.
        var claimable = await (from build in db.AcrossTenants(db.IndexBuilds)
            join repository in db.AcrossTenants(db.Repositories)
                on new { build.TenantId, build.RepositoryId } equals new { repository.TenantId, repository.RepositoryId }
            join tenant in db.AcrossTenants(db.Tenants) on build.TenantId equals tenant.TenantId
            where build.Origin == IndexBuildOrigin.InputsChanged
                && (build.State == IndexBuildState.Running
                    || build.State == IndexBuildState.Pending && tenant.State == TenantState.Active && repository.Lifecycle == RepositoryLifecycle.Active
                        && repository.IndexingEnabled && build.Generation == repository.DesiredGeneration && build.ArtifactFormat == format && build.OutputRevision == options.OutputRevision
                        && build.AttemptsUsed < options.MaximumAttempts && build.CapturedSettings.MaxPartitionBytes <= memory
                        && (from link in db.AcrossTenants(db.RepositoryConnections)
                            join connection in db.AcrossTenants(db.ForgeConnections)
                                on new { link.TenantId, link.ForgeConnectionId } equals new { connection.TenantId, connection.ForgeConnectionId }
                                            where link.TenantId == repository.TenantId && link.RepositoryId == repository.RepositoryId && link.Eligible && connection.Enabled
                                && connection.Provider == repository.Provider && connection.ForgeOrigin == repository.ForgeOrigin select link).Any())
            select build).CountAsync(cancellationToken);
        return Math.Max(1, indexers.Sum(x => x.Slots)) - claimable;
    }
}
