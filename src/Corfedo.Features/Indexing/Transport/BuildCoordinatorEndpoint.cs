using Corfedo.Contracts.Execution;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Features.Engine;
using Corfedo.Features.Fleet.Transport;
using Corfedo.Runtime.Execution;
using Grpc.Core;
using Corfedo.Features.Indexing.Claims;
using Corfedo.Features.Indexing.Completion;

namespace Corfedo.Features.Indexing.Transport;

public sealed class BuildCoordinatorEndpoint(OperationInvoker destination, EngineCallAuthentication authentication) : BuildCoordinator.BuildCoordinatorBase
{
    public override async Task<CompleteBuildResponse> CompleteBuild(CompleteBuildRequest request, ServerCallContext context)
    {
        using var admission = await IndexingIngress.Completion.EnterAsync(context.CancellationToken) ?? throw IndexingIngress.Full();
        var caller = authentication.Authenticate(context, request.Authority?.Node, NodeRole.Indexer);
        try { return await destination.InvokeSystemAsync(new CompleteEngineBuild { Caller = caller, Input = request.Clone() }, cancellationToken: context.CancellationToken); }
        catch (OperationFailure error) { throw new RpcException(EngineCallFailures.StatusOf(error)); }
    }
    public override async Task<ClaimBuildsResponse> ClaimBuilds(ClaimBuildsRequest request, ServerCallContext context)
    {
        using var admission = await IndexingIngress.Claim.EnterAsync(context.CancellationToken);
        if (admission is null) return new() { RetryAfterMs = 5000 };
        var caller = authentication.Authenticate(context, request.Node, NodeRole.Indexer);
        try { return await destination.InvokeSystemAsync(new ClaimEngineBuild { Caller = caller, Input = request.Clone() }, cancellationToken: context.CancellationToken); }
        catch (OperationFailure error) { throw new RpcException(EngineCallFailures.StatusOf(error)); }
    }
    public override async Task<ListCachePurgesResponse> ListCachePurges(ListCachePurgesRequest request, ServerCallContext context)
    {
        using var admission = await IndexingIngress.Purges.EnterAsync(context.CancellationToken) ?? throw IndexingIngress.Full();
        var caller = authentication.Authenticate(context, request.Node, NodeRole.Indexer);
        try { return await destination.InvokeSystemAsync(new CachePurges.ListCachePurges { Caller = caller, Input = request.Clone() }, cancellationToken: context.CancellationToken); }
        catch (OperationFailure error) { throw new RpcException(EngineCallFailures.StatusOf(error)); }
    }
    public override async Task<RenewBuildLeaseResponse> RenewBuildLease(RenewBuildLeaseRequest request, ServerCallContext context)
    {
        using var admission = await IndexingIngress.Renewal.EnterAsync(context.CancellationToken) ?? throw IndexingIngress.Full();
        var caller = authentication.Authenticate(context, request.Authority?.Node, NodeRole.Indexer);
        try { return await destination.InvokeSystemAsync(new UpdateEngineAttempt { Caller = caller, Authority = request.Authority!.Clone() }, cancellationToken: context.CancellationToken); }
        catch (OperationFailure error) { throw new RpcException(EngineCallFailures.StatusOf(error)); }
    }
    public override async Task<ReportBuildProgressResponse> ReportBuildProgress(ReportBuildProgressRequest request, ServerCallContext context)
    {
        using var admission = await IndexingIngress.Progress.EnterAsync(context.CancellationToken) ?? throw IndexingIngress.Full();
        var caller = authentication.Authenticate(context, request.Authority?.Node, NodeRole.Indexer);
        if (request.Progress is null) throw new RpcException(new Status(StatusCode.InvalidArgument, "Progress is required."));
        try
        {
            var result = await destination.InvokeSystemAsync(new UpdateEngineAttempt { Caller = caller, Authority = request.Authority!.Clone(), Progress = request.Progress.Clone(), Sequence = request.Sequence }, cancellationToken: context.CancellationToken);
            return new() { Decision = result.Decision };
        }
        catch (OperationFailure error) { throw new RpcException(EngineCallFailures.StatusOf(error)); }
    }
}
