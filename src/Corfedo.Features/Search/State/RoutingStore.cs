using System.Collections.Frozen;
using System.Threading.Channels;
using Corfedo.Contracts.Execution;
using Corfedo.Data.Entities.System;
using Corfedo.Runtime.Changes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Corfedo.Features.Search.State;

/// <summary>Startup-loaded routing with serialized, coalesced background replacement of affected repositories.</summary>
public sealed class RoutingStore(ReadContextFactory contexts, RoutingStoreOptions options, ILogger<RoutingStore> logger)
    : BackgroundService, IChangeFeedSubscriber
{
    private readonly SemaphoreSlim _reload = new(1);
    private readonly Lock _gate = new();
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(1);
    private readonly Dictionary<Guid, HashSet<long>?> _pending = [];
    private readonly HashSet<string> _nodes = new(StringComparer.Ordinal);
    private bool _all;
    private bool _failed;
    private IReadOnlyDictionary<Guid, RoutingView> _tenants = new Dictionary<Guid, RoutingView>();
    public long PolicyRevision { get; private set; }
    public int RetentionSeconds { get; private set; }

    internal RoutingView Capture(Guid tenant)
    {
        if (Volatile.Read(ref _failed)) throw new OperationFailure(FailureCode.Unavailable, "Routing refresh is unavailable; retry the operation.");
        return Volatile.Read(ref _tenants).GetValueOrDefault(tenant) ?? Empty(tenant);
    }

    public IReadOnlySet<ChangeKind> Kinds { get; } =
        FrozenSet.Create(ChangeKind.Catalogue, ChangeKind.SavedContext, ChangeKind.ServingPolicy, ChangeKind.Node, ChangeKind.Routing);

    // True when no applied change waits for a recapture; with ChangeFeedClock.AppliedThrough it tells that a commit's routing is installed.
    internal bool Settled
    {
        get { lock (_gate) return _pending.Count == 0 && _nodes.Count == 0 && !_all && _reload.CurrentCount == 1; }
    }

    private RoutingView Empty(Guid tenant) => new()
        {
            Key = new() { TenantId = tenant, PolicyRevision = PolicyRevision }, RetentionSeconds = RetentionSeconds, CapturedAt = default,
            NodeIds = [], Nodes = new(new Dictionary<string, NodeAuthority>()), Repositories = new(new Dictionary<long, CachedRepositoryRoute>())
        };

    public async Task ReloadAsync(CancellationToken cancellationToken)
    {
        await _reload.WaitAsync(cancellationToken);
        try
        {
            await ReloadAllAsync(cancellationToken);
        }
        finally
        {
            _reload.Release();
        }
    }

    private async Task ReloadAllAsync(CancellationToken ct)
    {
        await using var db = contexts.CreateDbContext();
        var policy = await db.ServingPolicies.AsNoTracking().SingleAsync(ct);
        var loaded = new Dictionary<Guid, RoutingView>();
        Guid? after = null;
        while (true)
        {
            var page = await (from catalogue in db.AcrossTenants(db.TenantCatalogueStates).AsNoTracking()
                join routing in db.AcrossTenants(db.TenantRoutingStates).AsNoTracking()
                    on catalogue.TenantId equals routing.TenantId into revisions
                from routing in revisions.DefaultIfEmpty()
                where after == null || catalogue.TenantId.CompareTo(after.Value) > 0
                orderby catalogue.TenantId
                select new TenantRoutingKey { TenantId = catalogue.TenantId, RoutingRevision = routing == null ? 0 : routing.Revision,
                    CatalogueRevision = catalogue.Revision, PolicyRevision = policy.Revision }).Take(128).ToArrayAsync(ct);
            foreach (var key in page) loaded[key.TenantId] = Empty(key.TenantId) with { Key = key, RetentionSeconds = policy.RetentionSeconds };
            RequireCapacity(loaded);
            if (page.Length < 128) break;
            after = page[^1].TenantId;
        }

        after = null;
        while (true)
        {
            var tenants = await db.AcrossTenants(db.RepositoryPublications).AsNoTracking()
                .Where(x => (x.ServingBuildId != null || x.RetainedBuildId != null) && (after == null || x.TenantId.CompareTo(after.Value) > 0))
                .Select(x => x.TenantId)
                .Distinct().OrderBy(x => x).Take(128).ToArrayAsync(ct);
            foreach (var tenant in tenants)
            {
                loaded[tenant] = await TenantRoutingCapture.ReadAsync(contexts, tenant, null, options, ct);
                RequireCapacity(loaded);
            }

            if (tenants.Length < 128) break;
            after = tenants[^1];
        }

        RequireCapacity(loaded);
        lock (_gate)
        {
            foreach (var (tenant, previous) in _tenants)
                if (loaded.TryGetValue(tenant, out var current))
                    loaded[tenant] = current with { Key = current.Key with { CatalogueRevision = Math.Max(current.Key.CatalogueRevision, previous.Key.CatalogueRevision) } };
                else loaded[tenant] = Empty(tenant) with { Key = previous.Key with { PolicyRevision = policy.Revision }, RetentionSeconds = policy.RetentionSeconds };
            RequireCapacity(loaded);
            PolicyRevision = policy.Revision;
            RetentionSeconds = policy.RetentionSeconds;
            Volatile.Write(ref _tenants, loaded);
            Volatile.Write(ref _failed, false);
        }
    }

    public void Apply(ChangeFeedTick tick)
    {
        lock (_gate)
        {
            foreach (var row in tick.Rows)
            {
                // Repository and saved-context rows both carry the tenant catalogue revision.
                if (row.Kind is ChangeKind.Catalogue or ChangeKind.SavedContext && row.TenantId is { } catalogueTenant)
                {
                    var tenants = new Dictionary<Guid, RoutingView>(Volatile.Read(ref _tenants));
                    var current = tenants.GetValueOrDefault(catalogueTenant) ?? Empty(catalogueTenant);
                    if (row.Revision > current.Key.CatalogueRevision)
                    {
                        tenants[catalogueTenant] = current with { Key = current.Key with { CatalogueRevision = row.Revision } };
                        RequireCapacity(tenants);
                        Volatile.Write(ref _tenants, tenants);
                    }
                }
                if (row.Kind == ChangeKind.ServingPolicy) _all = true;
                if (row.Kind == ChangeKind.Node && row.Key is { } node) _nodes.Add(node);
                if (row.Kind != ChangeKind.Routing || row.TenantId is not { } tenant) continue;
                if (row.Key is null) _pending[tenant] = null;
                else if (long.TryParse(row.Key, out var repository))
                {
                    if (!_pending.TryGetValue(tenant, out var repositories)) _pending[tenant] = repositories = [];
                    repositories?.Add(repository);
                }
            }
            if (_all || _nodes.Count != 0 || _pending.Count != 0) _wake.Writer.TryWrite(true);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var _ in _wake.Reader.ReadAllAsync(stoppingToken))
        {
            var failed = false;
            await _reload.WaitAsync(stoppingToken);
            try
            {
                Dictionary<Guid, HashSet<long>?> pending;
                string[] nodes;
                bool all;
                lock (_gate)
                {
                    pending = new(_pending);
                    nodes = _nodes.ToArray();
                    all = _all;
                    _pending.Clear();
                    _nodes.Clear();
                    _all = false;
                }

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                timeout.CancelAfter(options.RebuildTimeout);
                if (all) await ReloadAllAsync(timeout.Token);
                else
                {
                    await using var db = contexts.CreateDbContext();
                    foreach (var node in nodes)
                    {
                        var affected = await db.AcrossTenants(db.DesiredPlacements).AsNoTracking()
                            .Where(x => x.NodeId == node).Select(x => new { x.TenantId, x.RepositoryId }).Distinct()
                            .Take(4097).TagWith("Routing node repositories").ToArrayAsync(timeout.Token);
                        if (affected.Length > 4096) throw new OperationFailure(FailureCode.ResourceExhausted, "Node placement capacity exceeded.");
                        // Include removed placements so their cached replicas disappear too.
                        var prior = Volatile.Read(ref _tenants).SelectMany(t => t.Value.Repositories.Values
                            .Where(r => UsesNode(r, node)).Select(r => (TenantId: t.Key, r.RepositoryId)));
                        foreach (var item in affected.Select(x => (x.TenantId, x.RepositoryId)).Concat(prior).Distinct())
                        {
                            if (!pending.TryGetValue(item.TenantId, out var repositories)) pending[item.TenantId] = repositories = [];
                            repositories?.Add(item.RepositoryId);
                        }
                    }

                    // One capture per tenant covers every pending repository of that tenant.
                    foreach (var (tenant, repositories) in pending)
                    {
                        var ids = repositories?.Order().ToArray();
                        Install(await TenantRoutingCapture.ReadAsync(contexts, tenant, ids, options, timeout.Token), ids);
                    }

                    Volatile.Write(ref _failed, false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                Volatile.Write(ref _failed, true);
                logger.RefreshFailed(error);
                lock (_gate) _all = true;
                failed = true;
            }
            finally
            {
                _reload.Release();
            }

            // A failed refresh retries on its own: the feed applies no further rows unless routing changes again.
            if (failed)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                _wake.Writer.TryWrite(true);
            }
        }
    }

    // A capture of some repositories replaces exactly those routes; repositories without a publication leave the view.
    private void Install(RoutingView loaded, long[]? captured)
    {
        lock (_gate)
        {
            var tenants = new Dictionary<Guid, RoutingView>(Volatile.Read(ref _tenants));
            if (captured is not null && tenants.TryGetValue(loaded.Key.TenantId, out var previous))
            {
                var repositories = new Dictionary<long, CachedRepositoryRoute>(previous.Repositories);
                foreach (var id in captured) repositories.Remove(id);
                foreach (var (key, value) in loaded.Repositories) repositories[key] = value;
                var nodes = repositories.Values.SelectMany(route => (route.Serving?.Replicas ?? []).Concat(route.Retained?.Replicas ?? []))
                    .Select(replica => replica.Qualification).GroupBy(node => node.NodeId, StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.MaxBy(node => node.AuthorityRevision)!, StringComparer.Ordinal);
                foreach (var (key, value) in loaded.Nodes) nodes[key] = value;
                loaded = loaded with { Repositories = new(repositories), Nodes = new(nodes), NodeIds = nodes.Keys.ToArray() };
            }
            if (tenants.TryGetValue(loaded.Key.TenantId, out var existing))
                loaded = loaded with { Key = loaded.Key with { CatalogueRevision = Math.Max(existing.Key.CatalogueRevision, loaded.Key.CatalogueRevision) } };
            tenants[loaded.Key.TenantId] = loaded;
            RequireCapacity(tenants);
            Volatile.Write(ref _tenants, tenants);
        }
    }
    private static bool UsesNode(CachedRepositoryRoute route, string node) =>
        (route.Serving?.Replicas ?? []).Concat(route.Retained?.Replicas ?? []).Any(x => x.Node.NodeId == node);
    private void RequireCapacity(Dictionary<Guid, RoutingView> tenants)
    {
        var bytes = tenants.Values.Sum(t => 256L + t.Nodes.Count * 16384L + t.Repositories.Values.Sum(r => 1024L
            + (r.Serving?.Replicas ?? []).Concat(r.Retained?.Replicas ?? []).Sum(replica => 512L + replica.Shards.Count * 256L)));
        if (bytes > options.MaximumBytes) throw new OperationFailure(FailureCode.ResourceExhausted, "Routing exceeds the configured store capacity.");
    }
}

internal static partial class RoutingStoreLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Routing refresh failed; a full reload is retried in one second.")]
    internal static partial void RefreshFailed(this ILogger logger, Exception error);
}
