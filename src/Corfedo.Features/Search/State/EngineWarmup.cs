using System.Collections.Frozen;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Changes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Corfedo.Features.Search.Engine;

namespace Corfedo.Features.Search.State;

/// <summary>
/// Opens one connection to each search node generation when it becomes routable, so the first search does not pay for connection
/// setup. Node and fleet observation rows trigger it; it sees a node at the latest one health sweep after <see cref="NodeStore"/>
/// loads it routable. A failed warm-up is logged and not retried; reads connect on demand. Host shutdown cancels pending warm-ups
/// without logging.
/// </summary>
public sealed class EngineWarmup(NodeStore nodes, EngineConnections connections, IHostApplicationLifetime lifetime, ILogger<EngineWarmup> logger)
    : IChangeFeedSubscriber
{
    private static readonly FrozenSet<ChangeKind> Changes = [ChangeKind.Node, ChangeKind.FleetObservation];
    private readonly HashSet<EngineReadNode> _warmed = [];

    public IReadOnlySet<ChangeKind> Kinds => Changes;

    public Task ReloadAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Apply(ChangeFeedTick tick) => Warm(nodes.Current(tick.DatabaseNow).Values);

    internal void Warm(IEnumerable<NodeAuthority> current)
    {
        var routable = current.Where(x => x.Routable)
            .Select(x => new EngineReadNode { NodeId = x.NodeId, Incarnation = x.Incarnation, AuthorityRevision = x.AuthorityRevision,
                Endpoint = x.Endpoint, RevokedBefore = x.RevokedBefore })
            .ToHashSet();
        lock (_warmed)
        {
            _warmed.IntersectWith(routable);
            foreach (var node in routable)
                if (_warmed.Add(node)) _ = WarmAsync(node);
        }
    }

    private async Task WarmAsync(EngineReadNode node)
    {
        var stopping = lifetime.ApplicationStopping;
        try
        {
            await connections.WarmAsync(node, stopping);
        }
        catch (Exception error) when (!stopping.IsCancellationRequested)
        {
            logger.WarmupFailed(node.NodeId, error.GetType().Name);
        }
        catch (Exception) { }
    }
}

internal static partial class EngineWarmupLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Engine connection warm-up for node {NodeId} failed ({FailureType}); reads connect on demand.")]
    internal static partial void WarmupFailed(this ILogger logger, string nodeId, string failureType);
}
