using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.Fleet;
using Corfedo.Engine.Protocol.V1;
using Microsoft.Extensions.Logging;

namespace Corfedo.Features.Fleet.Nodes;

/// <summary>A change of a placement's diagnostic or excluded artifacts, logged after the readiness transaction commits.</summary>
internal sealed record ReadinessTransition
{
    public required string NodeId { get; init; }
    public required Guid TenantId { get; init; }
    public required string Placement { get; init; }
    public required ObservedPlacementState State { get; init; }
    public string? Code { get; init; }
    public string? Message { get; init; }
}

/// <summary>How a readiness report changed the node's recorded refusal.</summary>
internal enum RefusalChange { None, Refused, Updated, Cleared }

internal static partial class ReadinessDiagnostics
{
    /// <summary>
    /// Records the snapshot refusal a readiness report carries, or clears the recorded one when the report has none. The time stays while the
    /// node refuses the same revision. A refusal of a revision Control never issued, or with a malformed diagnostic, is invalid.
    /// </summary>
    public static RefusalChange ApplyRefusal(NodeManifestState manifest, AssignmentRefusal? refusal, DateTimeOffset now)
    {
        if (refusal is null)
        {
            if (manifest.RefusedRevision is null) return RefusalChange.None;
            manifest.RefusedRevision = null; manifest.RefusalCode = null; manifest.RefusalMessage = null; manifest.RefusedAt = null;
            return RefusalChange.Cleared;
        }
        if (refusal.SnapshotRevision is 0 || refusal.SnapshotRevision > (ulong)manifest.Revision || refusal.Diagnostic is not { } diagnostic
            || !EngineDiagnostics.Valid(diagnostic.Code, diagnostic.Message))
            throw new OperationFailure(FailureCode.InvalidArgument, "Readiness refusal is malformed.");
        var revision = (long)refusal.SnapshotRevision;
        if (manifest.RefusedRevision == revision && manifest.RefusalCode == diagnostic.Code && manifest.RefusalMessage == diagnostic.Message)
            return RefusalChange.None;
        var refused = manifest.RefusedRevision != revision;
        if (refused) manifest.RefusedAt = now;
        manifest.RefusedRevision = revision; manifest.RefusalCode = diagnostic.Code; manifest.RefusalMessage = diagnostic.Message;
        return refused ? RefusalChange.Refused : RefusalChange.Updated;
    }

    /// <summary>Logs a newly refused snapshot revision once, and the end of a refusal.</summary>
    public static void Log(ILogger logger, string nodeId, NodeManifestState manifest, RefusalChange change)
    {
        if (change == RefusalChange.Refused)
            logger.SnapshotRefused(nodeId, manifest.RefusedRevision!.Value, manifest.RefusalCode!, manifest.RefusalMessage!);
        else if (change == RefusalChange.Cleared)
            logger.SnapshotRefusalCleared(nodeId);
    }

    /// <summary>The first of at most eight reported diagnostics; false when any is malformed.</summary>
    public static bool TryRead(IReadOnlyCollection<Diagnostic> diagnostics, out Diagnostic? first)
    {
        first = diagnostics.FirstOrDefault();
        return diagnostics.Count <= 8 && diagnostics.All(d => EngineDiagnostics.Valid(d.Code, d.Message));
    }

    /// <summary>
    /// Stores the diagnostic of an exactly matching report; a ready placement has none. The first observation time stays while
    /// the same process reports the same code, so repeated heartbeats do not refresh it. Returns whether the code changed.
    /// </summary>
    public static bool Apply(IObservedDiagnostic target, ObservedPlacementState state, Diagnostic? diagnostic, bool restarted, DateTimeOffset now)
    {
        var code = state == ObservedPlacementState.Ready ? null : diagnostic?.Code;
        var changed = target.DiagnosticCode != code;
        if (changed || restarted) target.FailureObservedAt = code is null ? null : now;
        target.DiagnosticCode = code;
        target.DiagnosticMessage = code is null ? null : diagnostic!.Message;
        return changed;
    }

    public static void Log(ILogger logger, IEnumerable<ReadinessTransition> transitions)
    {
        foreach (var t in transitions)
            if (t.Code is null)
                logger.PlacementRecovered(t.Placement, t.NodeId, t.TenantId, t.State);
            else
                logger.PlacementDegraded(t.Placement, t.NodeId, t.TenantId, t.Code, t.Message, t.State);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Search node {NodeId} refused assignment snapshot {Revision}: {Code} ({Message}); it keeps serving the snapshot it holds.")]
    internal static partial void SnapshotRefused(this ILogger logger, string nodeId, long revision, string code, string message);
    [LoggerMessage(Level = LogLevel.Information, Message = "Search node {NodeId} no longer refuses an assignment snapshot.")]
    internal static partial void SnapshotRefusalCleared(this ILogger logger, string nodeId);
    [LoggerMessage(Level = LogLevel.Information, Message = "Engine placement {Placement} on node {NodeId} for tenant {TenantId} recovered; state {State}.")]
    internal static partial void PlacementRecovered(this ILogger logger, string placement, string nodeId, Guid tenantId, ObservedPlacementState state);
    [LoggerMessage(Level = LogLevel.Warning, Message = "Engine placement {Placement} on node {NodeId} for tenant {TenantId} reports {Code} ({Message}); state {State}.")]
    internal static partial void PlacementDegraded(this ILogger logger, string placement, string nodeId, Guid tenantId, string code, string? message, ObservedPlacementState state);
}
