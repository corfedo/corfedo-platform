using Corfedo.Contracts.Configuration;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Indexing;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Engine.Protocol.V1;
using System.Linq.Expressions;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Corfedo.Features.Engine;

namespace Corfedo.Features.Fleet;

public sealed class FleetPolicy : ISettings
{
    public static string Section => "Fleet:Policy";

    public TimeSpan HeartbeatTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan MissingGrace { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>The repository reconciliation runs one Control process converges at once.</summary>
    public int OperationConcurrency { get; init; } = 2;
    /// <summary>The lease of a reconciliation run, which Corfedo Work renews while the run lasts.</summary>
    public TimeSpan Claim { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>The interval after which a converged record runs again.</summary>
    public TimeSpan SafetySweep { get; init; } = TimeSpan.FromMinutes(15);
    /// <summary>When a record that is not converged runs again without a request.</summary>
    public TimeSpan Waiting { get; init; } = TimeSpan.FromSeconds(5);
    public void Validate()
    {
        if (HeartbeatTimeout < TimeSpan.FromSeconds(10) || HeartbeatTimeout > TimeSpan.FromMinutes(5)
            || MissingGrace < TimeSpan.FromSeconds(1) || MissingGrace > TimeSpan.FromMinutes(5)
            || OperationConcurrency is < 1 or > 16 || Claim < TimeSpan.FromSeconds(5) || Claim > TimeSpan.FromMinutes(5)
            || SafetySweep < TimeSpan.FromSeconds(1) || SafetySweep > TimeSpan.FromHours(1)
            || Waiting < TimeSpan.FromSeconds(1) || Waiting > TimeSpan.FromSeconds(30))
            throw new InvalidOperationException("Fleet timings and worker concurrency must remain within their bounded policy.");
    }
    /// <summary>A sweep interval longer than this, three health sweep intervals, is an interruption of Control's observation.</summary>
    public TimeSpan ObservationGap => Health.NodeHealthMonitor.Interval * 3;
    /// <summary>
    /// Whether a search node's copies count as ready: its process has not announced its stop, and its heartbeat is within
    /// <see cref="HeartbeatTimeout"/>. A draining node qualifies as an active one does.
    /// </summary>
    public bool Serving(EngineNode node, DateTimeOffset now, FleetObservationWindow observed) => node.Role == EngineNodeRole.Search
        && node.StoppedAt is null && observed.Effective(node.LastHeartbeatAt) > now - HeartbeatTimeout
        && EngineCompatibility.Searches(node);
    /// <summary>Whether a search node may receive new copies: it is active, not draining, and <see cref="Serving"/>.</summary>
    public bool Healthy(EngineNode node, DateTimeOffset now, FleetObservationWindow observed) =>
        node.State == EngineNodeState.Active && Serving(node, now, observed);
    /// <summary>
    /// Whether a search node, active or draining, keeps its copies: its heartbeat is within <see cref="HeartbeatTimeout"/> plus
    /// <see cref="MissingGrace"/>. A stop announcement does not end it.
    /// </summary>
    public bool Retain(EngineNode node, DateTimeOffset now, FleetObservationWindow observed) => node.Role == EngineNodeRole.Search
        && observed.Effective(node.LastHeartbeatAt) > now - HeartbeatTimeout - MissingGrace
        && EngineCompatibility.Searches(node);
    /// <summary>
    /// Whether an admitted search node, active or draining, may receive reads: its process has not announced its stop, and its raw
    /// heartbeat and its readiness report for the current incarnation are both within <see cref="HeartbeatTimeout"/>. Unobserved time is
    /// not excused; after an interruption reads return when the node reports again.
    /// </summary>
    public bool Routable(EngineNode node, bool admitted, NodeManifestState? manifest, DateTimeOffset now) => admitted
        && node.Role == EngineNodeRole.Search && node.StoppedAt is null
        && node.LastHeartbeatAt > now - HeartbeatTimeout
        && manifest is { } current && current.ReadinessIncarnation == node.Incarnation && current.LastReadinessAt > now - HeartbeatTimeout;
    /// <summary>An active, compatible search node that holds its copies only by its heartbeat, which is older than <see cref="Retain"/> allows.</summary>
    public bool HealthLost(EngineNode node, DateTimeOffset now, FleetObservationWindow observed) => node.Role == EngineNodeRole.Search
        && node.State == EngineNodeState.Active && EngineCompatibility.Searches(node) && !Retain(node, now, observed);
}

/// <summary>
/// The latest interval in which no Control instance observed heartbeats. Liveness checks use the effective heartbeat: a heartbeat
/// from before the interval is moved forward by its length, so the unobserved time does not count as silence while silence
/// observed before and after it does. Read routing keeps the raw heartbeat.
/// </summary>
public readonly record struct FleetObservationWindow
{
    public DateTimeOffset GapStartedAt { get; init; }
    public TimeSpan Gap { get; init; }
    public static FleetObservationWindow None => new() { GapStartedAt = DateTimeOffset.MinValue };

    public DateTimeOffset Effective(DateTimeOffset heartbeat) => heartbeat < GapStartedAt ? heartbeat + Gap : heartbeat;

    /// <summary>The query form of <c>Effective(LastHeartbeatAt) &gt; cutoff</c>.</summary>
    public Expression<Func<EngineNode, bool>> HeardAfter(DateTimeOffset cutoff)
    {
        DateTimeOffset start = GapStartedAt, shifted = cutoff - Gap;
        return n => n.LastHeartbeatAt > cutoff || n.LastHeartbeatAt < start && n.LastHeartbeatAt > shifted;
    }

    /// <summary>
    /// The window at <paramref name="now"/>. A row the sweep has not renewed within <see cref="FleetPolicy.ObservationGap"/> means
    /// observation is interrupted until the next sweep; that interruption counts as the latest one.
    /// </summary>
    public static async Task<FleetObservationWindow> ReadAsync(CorfedoDbContext db, FleetPolicy policy, DateTimeOffset now, CancellationToken ct)
    {
        var row = await db.FleetObservations.AsNoTracking().SingleOrDefaultAsync(ct);
        if (row is null) return None;
        return now - row.ObservedUntil > policy.ObservationGap ? new() { GapStartedAt = row.ObservedUntil, Gap = now - row.ObservedUntil }
            : new() { GapStartedAt = row.GapStartedAt, Gap = row.ObservingSince - row.GapStartedAt };
    }

    /// <summary>Records one sweep at the database time; several Control instances may record concurrently.</summary>
    public static Task<int> RecordAsync(CorfedoDbContext db, FleetPolicy policy, CancellationToken ct) => db.Database.ExecuteSqlInterpolatedAsync($"""
        WITH clock AS (SELECT clock_timestamp() AS now)
        INSERT INTO serving.observation AS o ("Id", "ObservedUntil", "GapStartedAt", "ObservingSince")
        SELECT 1, now, now, now FROM clock
        ON CONFLICT ("Id") DO UPDATE SET
            "GapStartedAt" = CASE WHEN EXCLUDED."ObservedUntil" - o."ObservedUntil" > {policy.ObservationGap} THEN o."ObservedUntil" ELSE o."GapStartedAt" END,
            "ObservingSince" = CASE WHEN EXCLUDED."ObservedUntil" - o."ObservedUntil" > {policy.ObservationGap} THEN EXCLUDED."ObservedUntil" ELSE o."ObservingSince" END,
            "ObservedUntil" = GREATEST(o."ObservedUntil", EXCLUDED."ObservedUntil")
        """, ct);
}

public static class FleetDatabaseClock
{
    public static Task<DateTimeOffset> ReadAsync(CorfedoDbContext db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<DateTimeOffset>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
}

public static class AcceptedArtifacts
{
    public static ArtifactReference Reference(IndexArtifact artifact, IndexBuild build) => Reference(artifact, build.PinnedCommit);
    public static ArtifactReference Reference(IndexArtifact artifact, string sourceRevision) => new()
    {
        ArtifactId = EngineGuid.ToBytes(artifact.ArtifactId), Kind = EngineArtifactKinds.Protocol(artifact.Kind),
        Content = new() { TenantId = EngineGuid.ToBytes(artifact.TenantId), RepositoryId = (ulong)artifact.RepositoryId,
            Build = new() { BuildId = EngineGuid.ToBytes(artifact.BuildId), Attempt = (uint)artifact.AttemptNumber }, SourceRevision = sourceRevision },
        FormatVersion = (uint)artifact.FormatVersion, Sha256 = ByteString.CopyFrom(artifact.ContentHash), SizeBytes = (ulong)artifact.SizeBytes,
        ResidentBytes = (ulong)artifact.ResidentBytes, Location = new() { Backend = artifact.StorageBackend, Key = artifact.StorageKey },
        Partition = artifact.PartitionCount is { } count ? new() { Ordinal = (uint)artifact.Ordinal, Count = (uint)count } : null
    };
    /// <summary>
    /// A build the pinned engine serves: accepted with its manifest, in a supported artifact format and at an output revision its search
    /// nodes read. Repository placement, routing and publication all use it.
    /// </summary>
    public static readonly Expression<Func<IndexBuild, bool>> Servable = build => build.State == IndexBuildState.Accepted
        && build.AcceptedManifestHash != null && EngineCompatibility.ArtifactFormats.Contains(build.ArtifactFormat)
        && build.OutputRevision >= EngineCompatibility.MinimumOutputRevision;
    private static readonly Func<IndexBuild, bool> ServableBuild = Servable.Compile();
    public static bool IsServable(IndexBuild build) => ServableBuild(build);
    public static bool Complete(IndexBuild build, IndexArtifact[] artifacts)
    {
        var shards = artifacts.Where(x => x.Kind == IndexArtifactKind.Shard).OrderBy(x => x.Ordinal).ToArray();
        return IsServable(build) && build.AcceptedManifestHash is { Length: 32 }
            && artifacts.Any(x => x.Kind == IndexArtifactKind.BuildManifest && x.ContentHash.SequenceEqual(build.AcceptedManifestHash))
            && shards.Length > 0 && shards.All(x => x.PartitionCount == shards.Length && EngineCompatibility.ArtifactFormats.Contains(x.FormatVersion))
            && shards.Select(x => x.Ordinal).SequenceEqual(Enumerable.Range(0, shards.Length));
    }
}
