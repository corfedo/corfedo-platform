using Corfedo.Runtime.Audit;
using System.Security.Cryptography;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Engine.Protocol.V1;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Corfedo.Work;
using Corfedo.Runtime.Changes;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Engine;
using Corfedo.Features.Fleet.NodeChanges;

namespace Corfedo.Features.Fleet.Nodes;

[Operation("fleet.engine.register", PlatformRole.Control)]
public sealed record RegisterEngineNode : IInstallationOperation<RegisterNodeResponse>
{
    public required EngineCaller Caller { get; init; }
    public required RegisterNodeRequest Input { get; init; }
}
[Operation("fleet.engine.heartbeat", PlatformRole.Control)]
public sealed record HeartbeatEngineNode : IInstallationOperation<HeartbeatResponse>
{
    public required EngineCaller Caller { get; init; }
    public required HeartbeatRequest Input { get; init; }
}
[Operation("fleet.engine.stop", PlatformRole.Control)]
public sealed record StopEngineNode : IInstallationOperation<StopNodeResponse>
{
    public required EngineCaller Caller { get; init; }
    public required StopNodeRequest Input { get; init; }
}

public sealed class RegisterEngineNodeHandler(CorfedoDbContext db, FleetPolicy policy, JobOperations jobs, AuditLog audit) : IOperationHandler<RegisterEngineNode, RegisterNodeResponse>
{
    public async ValueTask<RegisterNodeResponse> Handle(RegisterEngineNode request, CancellationToken cancellationToken)
    {
        var input = request.Input; var response = EngineCompatibility.Evaluate(input);
        if (response.Decision != LifecycleDecision.Accepted) return response;
        var incarnation = EngineGuid.FromBytes(input.Node.Incarnation);
        var hash = SHA256.HashData(input.ToByteArray());
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await EngineNodes.LockAsync(db, input.Node.NodeId, cancellationToken);
        var node = await db.EngineNodes.SingleOrDefaultAsync(x => x.NodeId == input.Node.NodeId, cancellationToken);
        var now = await FleetDatabaseClock.ReadAsync(db, cancellationToken);
        EngineNodeFences.RequireCertificate(request.Caller, input.Node.NodeId, (EngineNodeRole)input.Role, node, now);
        var prior = await db.EngineIncarnations.AsNoTracking().SingleOrDefaultAsync(x => x.NodeId == input.Node.NodeId && x.Incarnation == incarnation, cancellationToken);
        if (prior is not null)
        {
            if (node is null || EngineNodes.Decision(node, incarnation) != LifecycleDecision.Accepted || !hash.SequenceEqual(prior.RegistrationHash))
                return new() { Decision = LifecycleDecision.Fenced };
            // The request equals the accepted one, so a differing column is one the row lost or never had; the selection follows what the node
            // is told now.
            var changed = EngineRegistration.Apply(node, input, response.Selection);
            // A registration from before a revocation is not admitted. The same process returns with a certificate issued after it (the fence
            // above checked that) by registering again; it has no readiness under the new registration yet.
            if (node.RevokedBefore is { } revoked && node.RegisteredAt < revoked)
            {
                node.RegisteredAt = now; node.Routable = false; changed = true;
            }
            if (changed)
            {
                await NodeChangeWork.RecordAsync(db, jobs, node, cancellationToken);
                await db.SaveChangesAsync(cancellationToken); await transaction.CommitAsync(cancellationToken);
            }
            return response;
        }
        if (node is null)
        {
            node = new() { NodeId = input.Node.NodeId, Role = (EngineNodeRole)input.Role, State = EngineNodeState.Active };
            db.EngineNodes.Add(node);
            audit.Append(db, AuditSource.Engine(await audit.SystemActorAsync(db, cancellationToken)), AuditActions.EngineNodeAdmitted
                .For(AuditRef.Node(node.NodeId)).WithTime(now));
        }
        else
        {
            if (node.Role != (EngineNodeRole)input.Role) return new() { Decision = LifecycleDecision.Fenced };
            node.AuthorityRevision = checked(node.AuthorityRevision + 1);
            // A drain ends with the node's removal. When the previous process no longer keeps its copies (FleetPolicy.Retain on the row
            // before this registration renews it), the process registering under the node's ID is a new member of the pool and the node
            // becomes active. A process that returns while the previous one still keeps its copies is a restart; the node stays draining.
            if (node.State == EngineNodeState.Draining
                && !policy.Retain(node, now, await FleetObservationWindow.ReadAsync(db, policy, now, cancellationToken)))
                node.State = EngineNodeState.Active;
        }
        // The new process ends the stop of the one before it.
        node.Incarnation = incarnation; node.StoppedAt = null;
        EngineRegistration.Apply(node, input, response.Selection);
        node.HeartbeatSequence = 0;
        // Indexer admission and search liveness both compare against PostgreSQL time after the node lock.
        node.RegisteredAt = now;
        node.LastHeartbeatAt = node.RegisteredAt; node.Health = EngineNodeHealth.Healthy;
        // A new incarnation has no readiness yet; Control's assessment makes it routable again.
        node.Routable = false;
        if (node.Role == EngineNodeRole.Search)
        {
            var manifest = await db.NodeManifests.SingleOrDefaultAsync(x => x.NodeId == node.NodeId, cancellationToken);
            if (manifest is null) db.NodeManifests.Add(new() { NodeId = node.NodeId });
            else
            {
                manifest.Revision = checked(manifest.Revision + 1);
                manifest.ReadinessIncarnation = null; manifest.ReadinessRevision = null; manifest.LastReadinessAt = null;
            }
        }
        db.EngineIncarnations.Add(new() { NodeId = node.NodeId, Incarnation = incarnation, RegistrationHash = hash, RegisteredAt = node.RegisteredAt });
        ChangeFeed.Record(db, ChangeKind.Node, null, node.NodeId, node.AuthorityRevision);
        await NodeChangeWork.RequestAsync(db, jobs, node.NodeId, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return response;
    }
}

/// <summary>The columns of an engine node that come from its registration request, and the selection Control answers it with.</summary>
internal static class EngineRegistration
{
    /// <summary>Writes the request-derived columns and the selection on <paramref name="node"/>; returns whether any value changed.</summary>
    public static bool Apply(EngineNode node, RegisterNodeRequest input, EngineCompatibilitySelection selection)
    {
        var changed = false;
        T Value<T>(T current, T next)
        {
            if (EqualityComparer<T>.Default.Equals(current, next)) return current;
            changed = true; return next;
        }
        T[] Sequence<T>(T[] current, T[] next)
        {
            if (current.SequenceEqual(next)) return current;
            changed = true; return next;
        }
        node.EngineRelease = Value(node.EngineRelease, input.EngineRelease);
        node.ProtocolVersion = Value(node.ProtocolVersion, checked((int)selection.ProtocolVersion));
        node.ArtifactFormat = Value(node.ArtifactFormat, checked((int)selection.ArtifactFormat));
        node.SupportedProtocolVersions = Sequence(node.SupportedProtocolVersions, input.SupportedProtocolVersions.Select(x => (long)x).Order().ToArray());
        node.SupportedArtifactFormats = Sequence(node.SupportedArtifactFormats, input.SupportedArtifactFormats.Select(x => (long)x).Order().ToArray());
        node.StorageBackends = Sequence(node.StorageBackends, input.StorageBackends.Order(StringComparer.Ordinal).ToArray());
        node.OutputRevision = Value(node.OutputRevision, checked((int)(input.Indexer?.OutputRevision ?? 0)));
        node.Slots = Value(node.Slots, (int)(input.Indexer?.Slots ?? 0));
        node.MaximumBuildMemoryBytes = Value(node.MaximumBuildMemoryBytes, (decimal)(input.Indexer?.MaxBuildMemoryBytes ?? 0));
        node.ManagedMemoryBytes = Value(node.ManagedMemoryBytes, (decimal)(input.Search?.ManagedMemoryBytes ?? 0));
        node.MaximumDiskBytes = Value(node.MaximumDiskBytes, (decimal)(input.Search?.MaxDiskBytes ?? 0));
        node.MaximumArtifactBytes = Value(node.MaximumArtifactBytes, (decimal)(input.Search?.MaxArtifactBytes ?? 0));
        node.LoadConcurrency = Value(node.LoadConcurrency, (int)(input.Search?.MaxConcurrentLoads ?? 0));
        node.MaximumAssignments = Value(node.MaximumAssignments, (int)(input.Search?.MaxAssignments ?? 0));
        node.CacheId = Value(node.CacheId, input.Indexer is null ? null : EngineGuid.FromOptionalBytes(input.Indexer.CacheId));
        node.AdvertisedEndpoint = Value(node.AdvertisedEndpoint, input.AdvertisedEndpoint);
        node.Zone = Value(node.Zone, input.Zone.Length == 0 ? null : input.Zone);
        return changed;
    }
}

public sealed class HeartbeatEngineNodeHandler(CorfedoDbContext db, FleetPolicy policy, JobOperations jobs) : IOperationHandler<HeartbeatEngineNode, HeartbeatResponse>
{
    public async ValueTask<HeartbeatResponse> Handle(HeartbeatEngineNode request, CancellationToken cancellationToken)
    {
        var input = request.Input; var incarnation = EngineNodes.Incarnation(input.Node);
        if (input.Sequence == 0 || input.Indexer is { ActiveBuilds.Count: > 64 } || input.Indexer?.OccupiedSlots > 64)
            throw new OperationFailure(FailureCode.InvalidArgument, "Invalid heartbeat sequence or activity bounds.");
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await EngineNodes.LockAsync(db, input.Node.NodeId, cancellationToken);
        var node = await db.EngineNodes.SingleOrDefaultAsync(x => x.NodeId == input.Node.NodeId, cancellationToken);
        var decision = EngineNodes.Decision(node, incarnation);
        if (decision != LifecycleDecision.Accepted) return new() { Decision = decision };
        var now = await FleetDatabaseClock.ReadAsync(db, cancellationToken);
        EngineNodeFences.RequireBound(request.Caller, node!, now);
        if (input.Sequence > node!.HeartbeatSequence)
        {
            // A heartbeat older than the timeout only because Control did not observe it is no recovery.
            var recovered = node.Role == EngineNodeRole.Search && (node.Health != EngineNodeHealth.Healthy
                || node.LastHeartbeatAt <= now - policy.HeartbeatTimeout
                    && (await FleetObservationWindow.ReadAsync(db, policy, now, cancellationToken)).Effective(node.LastHeartbeatAt) <= now - policy.HeartbeatTimeout);
            node.HeartbeatSequence = input.Sequence;
            node.LastHeartbeatAt = now;
            // Readiness renewal: the node still holds exactly the report that set the current watermark. Placements assigned after
            // that report's revision are not covered by it, so renewal does not wait for the node to catch up with them.
            if (node.Role == EngineNodeRole.Search && input.ReadinessGeneration != 0)
            {
                var manifest = await db.NodeManifests.SingleAsync(x => x.NodeId == node.NodeId, cancellationToken);
                if ((ulong)manifest.ReadinessGeneration == input.ReadinessGeneration && manifest.ReadinessIncarnation == incarnation)
                    manifest.LastReadinessAt = now;
            }
            if (recovered)
            {
                node.Health = EngineNodeHealth.Healthy;
                await NodeChangeWork.RecordAsync(db, jobs, node, cancellationToken);
            }
            await db.SaveChangesAsync(cancellationToken); await transaction.CommitAsync(cancellationToken);
        }
        return new() { Decision = LifecycleDecision.Accepted, HeartbeatIntervalMs = 5000 };
    }
}

/// <summary>
/// Records that the process of a search node's current incarnation stops: sets <see cref="EngineNode.StoppedAt"/>, makes the node unroutable
/// and records the node change, so Gateways stop routing to it. The node's state and its copies stay. A repeated announcement changes
/// nothing; another incarnation or an unknown node receives its decision and changes nothing. An indexer's announcement is rejected and
/// changes nothing: a stopped indexer is known by the age of its heartbeat and the end of its leases.
/// </summary>
public sealed class StopEngineNodeHandler(CorfedoDbContext db, JobOperations jobs) : IOperationHandler<StopEngineNode, StopNodeResponse>
{
    public async ValueTask<StopNodeResponse> Handle(StopEngineNode request, CancellationToken cancellationToken)
    {
        var input = request.Input; var incarnation = EngineNodes.Incarnation(input.Node);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await EngineNodes.LockAsync(db, input.Node.NodeId, cancellationToken);
        var node = await db.EngineNodes.SingleOrDefaultAsync(x => x.NodeId == input.Node.NodeId, cancellationToken);
        if (node is null || node.Incarnation != incarnation) return new() { Decision = EngineNodes.Decision(node, incarnation) };
        var now = await FleetDatabaseClock.ReadAsync(db, cancellationToken);
        EngineNodeFences.RequireBound(request.Caller, node, now);
        if (node.Role != EngineNodeRole.Search) return new() { Decision = LifecycleDecision.Rejected };
        if (node.StoppedAt is null)
        {
            node.StoppedAt = now;
            node.Routable = false;
            await NodeChangeWork.RecordAsync(db, jobs, node, cancellationToken);
            await db.SaveChangesAsync(cancellationToken); await transaction.CommitAsync(cancellationToken);
        }
        return new() { Decision = LifecycleDecision.Accepted };
    }
}

internal static class EngineNodes
{
    // Registration and node authority serialize before repository/build operations.
    public static Task<int> LockAsync(CorfedoDbContext db, string nodeId, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"engine-node:" + nodeId}, 0))", cancellationToken);
    public static Guid Incarnation(NodeIdentity? node)
    {
        if (node is null || !EngineIdentity.ValidNodeId(node.NodeId)
            || !EngineGuid.TryFromBytes(node.Incarnation, out var incarnation) || incarnation == Guid.Empty)
            throw new OperationFailure(FailureCode.InvalidArgument, "A valid engine node and process incarnation are required.");
        return incarnation;
    }
    /// <summary>Whether a call of <paramref name="incarnation"/> is accepted: only the node's current incarnation, and only until it announced its stop.</summary>
    public static LifecycleDecision Decision(EngineNode? node, Guid incarnation) => node is null ? LifecycleDecision.Reregister
        : node.Incarnation != incarnation || node.StoppedAt is not null ? LifecycleDecision.Fenced : LifecycleDecision.Accepted;
}
