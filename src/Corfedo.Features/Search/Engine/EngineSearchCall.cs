using Corfedo.Engine.Protocol.V1;

namespace Corfedo.Features.Search.Engine;

/// <summary>Executes one pinned search, module ranking round, tally step or usage search against an admitted engine connection.</summary>
public sealed class EngineSearchCall(EngineConnections connections)
{
    public async Task<ModuleStatisticsResponse> ExecuteAsync(EngineReadNode node, ModuleStatisticsRequest request, DateTime deadline,
        Action dispatched, CancellationToken cancellationToken)
    {
        using var connection = connections.Get(node);
        cancellationToken.ThrowIfCancellationRequested();
        using var call = connection.Channel.Query.ModuleStatisticsAsync(request,
            deadline: deadline, cancellationToken: cancellationToken);
        dispatched();
        return await call.ResponseAsync;
    }

    public async Task<RankModulesResponse> ExecuteAsync(EngineReadNode node, RankModulesRequest request, DateTime deadline,
        Action dispatched, CancellationToken cancellationToken)
    {
        using var connection = connections.Get(node);
        cancellationToken.ThrowIfCancellationRequested();
        using var call = connection.Channel.Query.RankModulesAsync(request,
            deadline: deadline, cancellationToken: cancellationToken);
        dispatched();
        return await call.ResponseAsync;
    }

    public async Task<FindUsagesResponse> ExecuteAsync(EngineReadNode node, FindUsagesRequest request, DateTime deadline,
        Action dispatched, CancellationToken cancellationToken)
    {
        using var connection = connections.Get(node);
        cancellationToken.ThrowIfCancellationRequested();
        using var call = connection.Channel.Query.FindUsagesAsync(request,
            deadline: deadline, cancellationToken: cancellationToken);
        dispatched();
        return await call.ResponseAsync;
    }

    public async Task<SearchResponse> ExecuteAsync(EngineReadNode node, SearchRequest request, DateTime deadline,
        Action dispatched, CancellationToken cancellationToken)
    {
        using var connection = connections.Get(node);
        cancellationToken.ThrowIfCancellationRequested();
        using var call = connection.Channel.Query.SearchAsync(request,
            deadline: deadline, cancellationToken: cancellationToken);
        dispatched();
        return await call.ResponseAsync;
    }

    public async Task<TallyResponse> ExecuteAsync(EngineReadNode node, TallyRequest request, DateTime deadline,
        Action dispatched, CancellationToken cancellationToken)
    {
        using var connection = connections.Get(node);
        cancellationToken.ThrowIfCancellationRequested();
        using var call = connection.Channel.Query.TallyAsync(request,
            deadline: deadline, cancellationToken: cancellationToken);
        dispatched();
        return await call.ResponseAsync;
    }
}
