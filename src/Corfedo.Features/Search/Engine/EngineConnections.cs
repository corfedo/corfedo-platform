using Corfedo.Contracts.Configuration;
using Corfedo.Contracts.Execution;
using Corfedo.Engine.Protocol.V1;
using Corfedo.Runtime.Security;

namespace Corfedo.Features.Search.Engine;

public sealed record EngineConnectionOptions : ISettings
{
    public static string Section => "Search:EngineConnections";

    public int MaximumConnections { get; init; } = 256;
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public void Validate()
    {
        if (MaximumConnections is < 1 or > 1024 || ConnectTimeout < TimeSpan.FromSeconds(1) || ConnectTimeout > TimeSpan.FromSeconds(30))
            throw new InvalidOperationException("Gateway engine connections require bounded capacity and timeouts.");
    }
}

/// <summary>
/// Reuses connections only for nodes qualified by live Gateway admission, one per node incarnation, endpoint and revocation watermark. A
/// connection is retired when the Gateway's workload identity changes, when a CA leaves its bundle, and at the expiry of the server certificate
/// it accepted; pooled connections never idle out, so these are its only renewal points.
/// </summary>
public sealed class EngineConnections : IDisposable
{
    private readonly WorkloadCredentials _credentials;
    private readonly TimeProvider _time;
    private readonly EngineConnectionOptions _options;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _current = new(StringComparer.Ordinal);
    private readonly HashSet<Entry> _entries = [];
    private long _use;
    private bool _disposed;

    public EngineConnections(WorkloadCredentials credentials, TimeProvider time, EngineConnectionOptions options)
    {
        options.Validate();
        _credentials = credentials;
        _time = time;
        _options = options;
        _credentials.Changed += Renew;
    }

    public Lease Get(EngineReadNode qualified)
    {
        if (qualified.NodeId.Length is < 1 or > 128 || qualified.Incarnation == Guid.Empty || qualified.AuthorityRevision < 1)
            throw new OperationFailure(FailureCode.Unavailable, "An admitted engine incarnation is required.");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _current.TryGetValue(qualified.NodeId, out var entry);
            if (entry is null || !SameConnection(entry.Node, qualified) || entry.Channel.ServerNotAfter <= _time.GetUtcNow())
            {
                if (entry is not null && entry.Node.AuthorityRevision > qualified.AuthorityRevision)
                    throw new OperationFailure(FailureCode.Unavailable, "The captured engine incarnation is no longer current.");
                // Leased retired connections count too. Pressure cannot dispose a channel still used by another request.
                while (_entries.Count >= _options.MaximumConnections)
                {
                    var unused = _entries.Where(x => x.Pins == 0).MinBy(x => x.LastUse);
                    if (unused is null) throw new OperationFailure(FailureCode.ResourceExhausted, "Gateway engine connection admission is full.");
                    Retire(unused);
                }
                if (entry is not null) Retire(entry);
                entry = new() { Node = qualified with { }, Channel = new(qualified, _credentials, _time, _options.ConnectTimeout) };
                _entries.Add(entry);
                _current[qualified.NodeId] = entry;
            }
            entry.Pins++;
            entry.LastUse = ++_use;
            return new(this, entry);
        }
    }

    /// <summary>
    /// Opens a routable node's connection with a health check, so its first read skips TCP, TLS and HTTP/2 setup and finds the gRPC client
    /// compiled.
    /// </summary>
    public async Task WarmAsync(EngineReadNode node, CancellationToken ct)
    {
        using var lease = Get(node);
        await lease.Channel.Health.CheckAsync(new() { Service = EngineQuery.Descriptor.FullName },
            deadline: DateTime.UtcNow + _options.ConnectTimeout, cancellationToken: ct);
    }

    private void Renew(WorkloadCredentialChange change)
    {
        if (change == WorkloadCredentialChange.TrustAdded) return;
        lock (_gate) foreach (var entry in _current.Values.ToArray()) Retire(entry);
    }

    private static bool SameConnection(EngineReadNode first, EngineReadNode second) => first.Incarnation == second.Incarnation
        && first.Endpoint == second.Endpoint && first.RevokedBefore == second.RevokedBefore;
    private void Retire(Entry entry)
    {
        entry.Retired = true;
        if (_current.TryGetValue(entry.Node.NodeId, out var current) && ReferenceEquals(entry, current)) _current.Remove(entry.Node.NodeId);
        if (entry.Pins == 0) Remove(entry);
    }
    private void Remove(Entry entry)
    {
        _entries.Remove(entry);
        entry.Channel.Dispose();
    }
    private void Release(Entry entry)
    {
        lock (_gate)
        {
            entry.Pins--;
            entry.LastUse = ++_use;
            if (entry.Retired && entry.Pins == 0) Remove(entry);
        }
    }
    public void Dispose()
    {
        _credentials.Changed -= Renew;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var entry in _entries.ToArray())
            {
                entry.Retired = true;
                Remove(entry);
            }
            _current.Clear();
        }
    }
    internal sealed class Entry
    {
        public required EngineReadNode Node { get; init; }
        public required EngineReadChannel Channel { get; init; }
        public int Pins;
        public long LastUse;
        public bool Retired;
    }
    public sealed class Lease : IDisposable
    {
        private EngineConnections? _owner;
        private readonly Entry _entry;
        public EngineReadChannel Channel => _entry.Channel;
        internal Lease(EngineConnections owner, Entry entry)
        {
            _owner = owner;
            _entry = entry;
        }
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(_entry);
    }
}
