using Corfedo.Contracts.Execution;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Engine;
using Corfedo.Features.Fleet.Nodes;
using Corfedo.Runtime.Execution;
using Grpc.Core;

namespace Corfedo.Features.Fleet.Transport;

public sealed class EngineLifecycleEndpoint(OperationInvoker destination, EngineCallAuthentication authentication)
    : EngineNodeLifecycle.EngineNodeLifecycleBase
{
    public override async Task<RegisterNodeResponse> RegisterNode(RegisterNodeRequest request, ServerCallContext context)
    {
        var caller = authentication.Authenticate(context, request.Node, request.Role);
        try { return await destination.InvokeSystemAsync(new RegisterEngineNode { Caller = caller, Input = request.Clone() }, cancellationToken: context.CancellationToken); }
        catch (OperationFailure error) { throw new RpcException(EngineCallFailures.StatusOf(error)); }
    }
    public override async Task<HeartbeatResponse> Heartbeat(HeartbeatRequest request, ServerCallContext context)
    {
        var caller = authentication.Authenticate(context, request.Node);
        try { return await destination.InvokeSystemAsync(new HeartbeatEngineNode { Caller = caller, Input = request.Clone() }, cancellationToken: context.CancellationToken); }
        catch (OperationFailure error) { throw new RpcException(EngineCallFailures.StatusOf(error)); }
    }
    public override async Task<StopNodeResponse> StopNode(StopNodeRequest request, ServerCallContext context)
    {
        var caller = authentication.Authenticate(context, request.Node);
        try { return await destination.InvokeSystemAsync(new StopEngineNode { Caller = caller, Input = request.Clone() }, cancellationToken: context.CancellationToken); }
        catch (OperationFailure error) { throw new RpcException(EngineCallFailures.StatusOf(error)); }
    }
}
