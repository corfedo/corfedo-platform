using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Engine;
using Corfedo.Features.Fleet.Nodes;
using Corfedo.Runtime.Execution;
using Corfedo.Contracts.Execution;
using Grpc.Core;

namespace Corfedo.Features.Fleet.Transport;

public sealed class EngineFleetEndpoint(OperationInvoker destination, EngineCallAuthentication authentication, TimeProvider time)
    : EngineFleet.EngineFleetBase
{
    public override async Task WatchAssignments(WatchAssignmentsRequest request, IServerStreamWriter<AssignmentPart> responseStream, ServerCallContext context)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1), time);
        ulong revision = 0;
        do
        {
            var caller = authentication.Authenticate(context, request.Node, NodeRole.Search);
            AssignmentSnapshot? snapshot;
            try { snapshot = await destination.InvokeSystemAsync(new ReadEngineAssignments { Caller = caller, Node = request.Node.Clone(), KnownRevision = revision }, cancellationToken: context.CancellationToken); }
            catch (OperationFailure error) { throw new RpcException(EngineCallFailures.StatusOf(error)); }
            if (snapshot is not null)
            {
                // Every set is written to its last part; the node applies it there.
                foreach (var part in NodeAssignments.Parts(snapshot)) await responseStream.WriteAsync(part, context.CancellationToken);
                revision = snapshot.SnapshotRevision;
            }
        } while (await timer.WaitForNextTickAsync(context.CancellationToken));
    }

    public override async Task<ReportReadinessResponse> ReportReadiness(IAsyncStreamReader<ReadinessPart> requestStream, ServerCallContext context)
    {
        // One stream is one report: its parts are merged and observed once, when the stream ends. A stream cut early observes nothing.
        ReportReadinessRequest? report = null;
        EngineCaller? caller = null;
        while (await requestStream.MoveNext(context.CancellationToken))
        {
            var part = requestStream.Current;
            if (report is null)
            {
                caller = authentication.Authenticate(context, part.Node, NodeRole.Search);
                report = new() { Node = part.Node, SnapshotRevision = part.SnapshotRevision, Refusal = part.Refusal };
            }
            else if (!Equals(part.Node, report.Node) || part.SnapshotRevision != report.SnapshotRevision || part.Refusal is not null)
                throw Invalid("Readiness parts name different nodes or snapshot revisions.");
            report.Artifacts.Add(part.Artifacts);
            // The count bounds the report's bytes before the node's own assignment count is checked.
            if (report.Artifacts.Count > EngineLimits.MaxNodeAssignments) throw Invalid("Readiness exceeds the assignment bounds.");
        }
        if (report is null) throw Invalid("Readiness has no parts.");
        try { return await destination.InvokeSystemAsync(new ObserveEngineReadiness { Caller = caller!, Input = report }, cancellationToken: context.CancellationToken); }
        catch (OperationFailure error) { throw new RpcException(EngineCallFailures.StatusOf(error)); }
    }

    private static RpcException Invalid(string message) => new(new Status(StatusCode.InvalidArgument, message));
}
