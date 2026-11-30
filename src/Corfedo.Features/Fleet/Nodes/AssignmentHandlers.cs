using System.Data;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Engine.Protocol.V1;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Corfedo.Work;
using Corfedo.Features.Engine;
using Corfedo.Features.Fleet.NodeChanges;

namespace Corfedo.Features.Fleet.Nodes;

[Operation("fleet.engine.read_assignments", PlatformRole.Control)]
public sealed record ReadEngineAssignments : IInstallationOperation<AssignmentSnapshot?>
{
    public required EngineCaller Caller { get; init; }
    public required NodeIdentity Node { get; init; }
    /// <summary>The snapshot revision the caller holds. A matching manifest revision returns null without reading assignments.</summary>
    public ulong? KnownRevision { get; init; }
}
[Operation("fleet.engine.observe_readiness", PlatformRole.Control)]
public sealed record ObserveEngineReadiness : IInstallationOperation<ReportReadinessResponse>
{
    public required EngineCaller Caller { get; init; }
    public required ReportReadinessRequest Input { get; init; }
}

public sealed class ReadEngineAssignmentsHandler(CorfedoDbContext db) : IOperationHandler<ReadEngineAssignments, AssignmentSnapshot?>
{
    public async ValueTask<AssignmentSnapshot?> Handle(ReadEngineAssignments request, CancellationToken cancellationToken)
    {
        var incarnation = EngineNodes.Incarnation(request.Node);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var node = await db.EngineNodes.AsNoTracking().SingleOrDefaultAsync(x => x.NodeId == request.Node.NodeId, cancellationToken);
        if (EngineNodes.Decision(node, incarnation) != LifecycleDecision.Accepted || node!.Role != EngineNodeRole.Search)
            throw new OperationFailure(FailureCode.Conflict, "Search node incarnation is fenced.");
        EngineNodeFences.RequireBound(request.Caller, node, await FleetDatabaseClock.ReadAsync(db, cancellationToken));
        if (request.KnownRevision is { } known
            && known == (ulong)await db.NodeManifests.Where(x => x.NodeId == node.NodeId).Select(x => x.Revision).SingleAsync(cancellationToken))
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }
        var snapshot = await NodeAssignments.ReadAsync(db, node, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return snapshot;
    }
}

public sealed class ObserveEngineReadinessHandler(CorfedoDbContext db, JobOperations jobs, FleetDemand demand, ILogger<ObserveEngineReadinessHandler> logger)
    : IOperationHandler<ObserveEngineReadiness, ReportReadinessResponse>
{
    public async ValueTask<ReportReadinessResponse> Handle(ObserveEngineReadiness request, CancellationToken cancellationToken)
    {
        var input = request.Input; var incarnation = EngineNodes.Incarnation(input.Node);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await EngineNodes.LockAsync(db, input.Node.NodeId, cancellationToken);
        var node = await db.EngineNodes.SingleOrDefaultAsync(x => x.NodeId == input.Node.NodeId, cancellationToken);
        if (EngineNodes.Decision(node, incarnation) != LifecycleDecision.Accepted || node!.Role != EngineNodeRole.Search)
            return new() { IncarnationAccepted = false };
        var now = await FleetDatabaseClock.ReadAsync(db, cancellationToken);
        EngineNodeFences.RequireBound(request.Caller, node, now);
        // A report holds at most one entry per assignment the node accepts.
        if (input.Artifacts.Count > node.MaximumAssignments)
            throw new OperationFailure(FailureCode.InvalidArgument, "Readiness exceeds the node's assignments.");
        var manifest = await db.NodeManifests.SingleAsync(x => x.NodeId == node.NodeId, cancellationToken);
        // A refusing node keeps the snapshot it holds and reports its revision, so the refusal is read before the revision check.
        var refusal = ReadinessDiagnostics.ApplyRefusal(manifest, input.Refusal, now);
        // A report describes the node's set at its revision, which may trail the manifest under churn. It covers the placements assigned
        // at or before that revision, the ones whose assignment revision the watermark compares. A report below the current watermark
        // or above the manifest is delayed or invalid: it cannot refresh observations or fence the current process.
        var qualified = manifest.ReadinessIncarnation == incarnation;
        var floor = qualified ? manifest.ReadinessRevision!.Value : 1;
        if (input.SnapshotRevision < (ulong)floor || input.SnapshotRevision > (ulong)manifest.Revision)
        {
            if (refusal != RefusalChange.None) { await db.SaveChangesAsync(cancellationToken); await transaction.CommitAsync(cancellationToken); }
            ReadinessDiagnostics.Log(logger, node.NodeId, manifest, refusal);
            return new() { IncarnationAccepted = true };
        }
        var revision = (long)input.SnapshotRevision; var head = revision == manifest.Revision;
        var desired = (await NodeAssignments.ShardsAsync(db, node.NodeId, cancellationToken)).Where(x => x.Placement.AssignmentRevision <= revision).ToArray();
        var observed = await db.AcrossTenants(db.ObservedPlacements).Where(x => x.NodeId == node.NodeId)
            .ToDictionaryAsync(x => (x.BuildId, x.Kind, x.Ordinal), cancellationToken);
        var reports = input.Artifacts.ToLookup(x => x.ArtifactId);
        var transitions = new List<ReadinessTransition>(); var repositories = new HashSet<(Guid TenantId, long RepositoryId)>();
        // At the manifest revision the report lists exactly the placements; below it, it may also list placements removed since.
        var exact = !head || input.Artifacts.Count == desired.Length;
        foreach (var row in desired)
        {
            var placement = row.Placement;
            var current = observed.GetValueOrDefault((placement.BuildId, placement.Kind, placement.Ordinal));
            var matches = reports[EngineGuid.ToBytes(row.Artifact.ArtifactId)].ToArray();
            var report = matches.Length == 1 ? matches[0] : null;
            ObservedPlacementState? state = report?.State switch
            {
                PlacementState.Loading => ObservedPlacementState.Loading,
                PlacementState.Ready => ObservedPlacementState.Ready,
                PlacementState.Failed => ObservedPlacementState.Failed,
                _ => null
            };
            Diagnostic? diagnostic = null;
            if (report is null || state is null || report.AssignmentRevision != (ulong)placement.AssignmentRevision
                || !ReadinessDiagnostics.TryRead(report.Diagnostics, out diagnostic))
            {
                exact = false;
                if (current is not null) { db.ObservedPlacements.Remove(current); repositories.Add((placement.TenantId, placement.RepositoryId)); }
                continue;
            }
            var added = current is null;
            current ??= db.ObservedPlacements.Add(new() { NodeId = node.NodeId, TenantId = placement.TenantId, RepositoryId = placement.RepositoryId,
                BuildId = placement.BuildId, Kind = placement.Kind, Ordinal = placement.Ordinal }).Entity;
            var restarted = current.NodeIncarnation != incarnation;
            if (added || restarted || current.AssignmentRevision != placement.AssignmentRevision || current.State != state)
            {
                current.NodeIncarnation = incarnation; current.AssignmentRevision = placement.AssignmentRevision;
                current.State = state.Value; current.StateChangedAt = now;
                repositories.Add((placement.TenantId, placement.RepositoryId));
            }
            if (ReadinessDiagnostics.Apply(current, current.State, diagnostic, restarted, now))
            {
                repositories.Add((placement.TenantId, placement.RepositoryId));
                transitions.Add(new() { NodeId = node.NodeId, TenantId = placement.TenantId, State = current.State,
                    Placement = $"shard artifact {row.Artifact.ArtifactId} of repository {placement.RepositoryId}",
                    Code = current.DiagnosticCode, Message = current.DiagnosticMessage });
            }
        }
        // Gaining or losing the watermark changes the node's eligibility; a newer revision of a held watermark does not.
        manifest.ReadinessGeneration = checked(manifest.ReadinessGeneration + 1);
        if (exact) { manifest.ReadinessIncarnation = incarnation; manifest.ReadinessRevision = revision; manifest.LastReadinessAt = now; }
        else { manifest.ReadinessIncarnation = null; manifest.ReadinessRevision = null; manifest.LastReadinessAt = null; node.Routable = false; }
        await ReadinessChanges.RequestAsync(db, demand, repositories, cancellationToken);
        if (exact != qualified) await NodeChangeWork.RecordAsync(db, jobs, node, cancellationToken);
        await db.SaveChangesAsync(cancellationToken); await transaction.CommitAsync(cancellationToken);
        ReadinessDiagnostics.Log(logger, transitions);
        ReadinessDiagnostics.Log(logger, node.NodeId, manifest, refusal);
        return new() { IncarnationAccepted = true, ReadinessGeneration = (ulong)manifest.ReadinessGeneration };
    }
}
