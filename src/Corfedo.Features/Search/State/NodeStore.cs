using System.Collections.Frozen;
using System.Threading.Channels;
using Corfedo.Data.Context;
using Corfedo.Data.Entities.System;
using Corfedo.Features.Fleet;
using Corfedo.Runtime.Changes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Corfedo.Features.Search.State;

/// <summary>
/// Control's verdict for every search node and the time Control last observed the fleet. Loaded at startup and after a feed gap,
/// and again in the background after <c>Node</c> and <c>FleetObservation</c> rows. A failed load keeps the previous value and is
/// retried on the next row; Control's sweep announces itself every few seconds, and an outdated observation fails closed by itself.
/// </summary>
public sealed class NodeStore(ReadContextFactory contexts, FleetPolicy policy, ILogger<NodeStore> logger) : BackgroundService, IChangeFeedSubscriber
{
    private static readonly FrozenSet<ChangeKind> Changes = [ChangeKind.Node, ChangeKind.FleetObservation];
    private static readonly IReadOnlyDictionary<string, NodeAuthority> None = new Dictionary<string, NodeAuthority>();
    private readonly SemaphoreSlim _load = new(1);
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private Loaded _loaded = new() { Nodes = None, ObservedUntil = DateTimeOffset.MinValue };

    public IReadOnlySet<ChangeKind> Kinds => Changes;

    /// <summary>Every search node as last loaded, whether or not Control's observation is current.</summary>
    public IReadOnlyDictionary<string, NodeAuthority> Nodes => Volatile.Read(ref _loaded).Nodes;

    /// <summary>
    /// The nodes whose routability may be trusted at <paramref name="now"/> (database time): every node while Control observed the
    /// fleet within the heartbeat timeout, none otherwise.
    /// </summary>
    public IReadOnlyDictionary<string, NodeAuthority> Current(DateTimeOffset now)
    {
        var loaded = Volatile.Read(ref _loaded);
        return loaded.ObservedUntil > now - policy.HeartbeatTimeout ? loaded.Nodes : None;
    }

    public Task ReloadAsync(CancellationToken cancellationToken) => LoadAsync(cancellationToken);

    public void Apply(ChangeFeedTick tick) => _wake.Writer.TryWrite(true);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var _ in _wake.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                await LoadAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                logger.LoadFailed(error.GetType().Name);
            }
        }
    }

    // Loads run one at a time and each reads current rows, so a later load never installs older state than an earlier one.
    private async Task LoadAsync(CancellationToken ct)
    {
        await _load.WaitAsync(ct);
        try
        {
            await using var db = contexts.CreateDbContext();
            var nodes = await NodeAuthorityQuery.Read(db, null).TagWith("Gateway nodes").ToDictionaryAsync(x => x.NodeId, StringComparer.Ordinal, ct);
            var observed = await db.FleetObservations.IgnoreQueryFilters([CorfedoQueryFilters.InstallationAccess]).AsNoTracking()
                .Select(x => (DateTimeOffset?)x.ObservedUntil).SingleOrDefaultAsync(ct) ?? DateTimeOffset.MinValue;
            Volatile.Write(ref _loaded, new() { Nodes = nodes, ObservedUntil = observed });
        }
        finally
        {
            _load.Release();
        }
    }

    private sealed record Loaded
    {
        public required IReadOnlyDictionary<string, NodeAuthority> Nodes { get; init; }
        public required DateTimeOffset ObservedUntil { get; init; }
    }
}

internal static partial class NodeStoreLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Gateway node load failed ({FailureType}); the next node or fleet observation change retries it.")]
    internal static partial void LoadFailed(this ILogger logger, string failureType);
}
