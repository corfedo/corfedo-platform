using Corfedo.Contracts.Configuration;
using Corfedo.Contracts.Execution;

namespace Corfedo.Features.Search.Reads;

/// <summary>
/// The places of one admission lane in a Gateway process: requests per instance, tenant and actor, and engine calls per node, each
/// active or queued. Additional Gateway replicas multiply them.
/// </summary>
public record ReadAdmissionLimits
{
    // Admission keeps one actor or tenant from holding all of a node's compute and keeps queues within what the deadline serves; it does
    // not refuse a working session. One actor's places cover several clients and agent runs at once: an agent reads up to
    // Ai:Execution:ToolConcurrency − 1 tools plus Ai:Scripting:CallConcurrency script calls at a time, and subagents multiply that.
    public int ActiveRequests { get; init; } = 256;
    public int QueuedRequests { get; init; } = 2048;
    public int ActivePerTenant { get; init; } = 64;
    public int QueuedPerTenant { get; init; } = 1024;
    public int ActivePerActor { get; init; } = 16;
    public int QueuedPerActor { get; init; } = 256;
    public int ActivePerNode { get; init; } = 64;
    public int QueuedPerNode { get; init; } = 1024;
    public virtual void Validate()
    {
        if (ActiveRequests is < 1 or > 1024 || ActivePerTenant is < 1 or > 1024 || ActivePerActor is < 1 or > 1024
            || ActivePerTenant > ActiveRequests || ActivePerActor > ActivePerTenant
            || QueuedRequests is < 0 or > 4096 || QueuedPerTenant is < 0 or > 4096 || QueuedPerActor is < 0 or > 4096
            || QueuedPerTenant > QueuedRequests || QueuedPerActor > QueuedPerTenant
            || ActivePerNode is < 1 or > 1024 || QueuedPerNode is < 0 or > 4096)
            throw new InvalidOperationException("Gateway read admission requires bounded per-process places.");
    }
}

/// <summary>
/// The tally's admission lane (<c>Search:Tally</c>). Its places are counted apart from the other reads', so the web interface's counts
/// never take a search's place, and it sends fewer engine calls to a node at once, so a node keeps most of its capacity for searches.
/// </summary>
public sealed record TallyAdmissionOptions : ReadAdmissionLimits, ISettings
{
    public static string Section => "Search:Tally";

    // One tally per search a person submits; a new search makes the previous tally obsolete, so few wait.
    public TallyAdmissionOptions()
    {
        ActiveRequests = 64;
        QueuedRequests = 256;
        ActivePerTenant = 16;
        QueuedPerTenant = 64;
        ActivePerActor = 2;
        QueuedPerActor = 4;
        ActivePerNode = 16;
        QueuedPerNode = 256;
    }
}

/// <summary>The tally's admission lane, apart from <see cref="ReadAdmission"/>'s.</summary>
public sealed class TallyAdmission(TallyAdmissionOptions options) : ReadAdmission(options);

/// <summary>Per-Gateway admission grants instance, tenant and actor places together; sessions never create additional actor allowance.</summary>
public class ReadAdmission
{
    private readonly ReadAdmissionLimits _options;
    private readonly Lock _gate = new();
    private readonly Counts _instance = new();
    private readonly Dictionary<Guid, Counts> _tenants = [];
    private readonly Dictionary<Guid, Counts> _actors = [];
    private readonly LinkedList<Waiting> _waiting = [];
    private readonly Dictionary<string, NodeGate> _nodes = new(StringComparer.Ordinal);
    public ReadAdmission(ReadAdmissionLimits options)
    {
        options.Validate();
        _options = options;
    }

    public async Task<RequestLease> EnterAsync(Guid tenant, Guid actor, ReadBudget budget)
    {
        if (tenant == Guid.Empty || actor == Guid.Empty) throw new OperationFailure(FailureCode.PermissionDenied, "Read admission requires tenant and actor identity.");
        budget.Check();
        Waiting request;
        lock (_gate)
        {
            request = new() { TenantId = tenant, ActorId = actor, Tenant = _tenants.GetValueOrDefault(tenant) ?? new(),
                Actor = _actors.GetValueOrDefault(actor) ?? new(), Budget = budget };
            var available = Available(request);
            if (!available && Full(request) is { } full) throw full;
            _tenants[tenant] = request.Tenant;
            _actors[actor] = request.Actor;
            if (available) Grant(request);
            else
            {
                Queued(request, 1);
                request.Position = _waiting.AddLast(request);
            }
        }
        using var cancellation = budget.Token.Register(() => Cancel(request));
        try
        {
            var lease = await request.Ready.Task;
            try
            {
                budget.Check();
                return lease;
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }
        catch (OperationCanceledException)
        {
            budget.Check();
            throw;
        }
    }

    // The queue limit that refuses a request without a free place, naming whose reads fill it.
    private OperationFailure? Full(Waiting request) =>
        request.Actor.Queued >= _options.QueuedPerActor ? Full("Too many of your reads are running at once; retry when some finish.")
        : request.Tenant.Queued >= _options.QueuedPerTenant ? Full("Too many reads are running in this workspace; retry shortly.")
        : _instance.Queued >= _options.QueuedRequests ? Full("The server is running too many reads; retry shortly.") : null;
    private bool Available(Waiting request) => _instance.Active < _options.ActiveRequests && request.Tenant.Active < _options.ActivePerTenant
        && request.Actor.Active < _options.ActivePerActor;
    private void Grant(Waiting request)
    {
        _instance.Active++;
        request.Tenant.Active++;
        request.Actor.Active++;
        request.Ready.SetResult(new(this, request));
    }
    private void Queued(Waiting request, int change)
    {
        _instance.Queued += change;
        request.Tenant.Queued += change;
        request.Actor.Queued += change;
    }
    private void Cancel(Waiting request)
    {
        lock (_gate)
        {
            if (request.Position is null) return;
            _waiting.Remove(request.Position);
            request.Position = null;
            Queued(request, -1);
            request.Ready.TrySetCanceled(request.Budget.Token);
            Trim(request);
            Pump();
        }
    }
    private void Release(Waiting request)
    {
        lock (_gate)
        {
            _instance.Active--;
            request.Tenant.Active--;
            request.Actor.Active--;
            Pump();
            Trim(request);
        }
    }
    private void Pump()
    {
        // The queue is bounded. A blocked actor must not prevent another eligible tenant/actor from using free places.
        for (var position = _waiting.First; position is not null;)
        {
            var next = position.Next;
            var request = position.Value;
            if (Available(request) && !request.Budget.Token.IsCancellationRequested)
            {
                _waiting.Remove(position);
                request.Position = null;
                Queued(request, -1);
                Grant(request);
            }
            position = next;
        }
    }
    private void Trim(Waiting request)
    {
        if (request.Tenant.Active == 0 && request.Tenant.Queued == 0) _tenants.Remove(request.TenantId);
        if (request.Actor.Active == 0 && request.Actor.Queued == 0) _actors.Remove(request.ActorId);
    }

    private async Task<IDisposable> EnterNodeAsync(string nodeId, ReadBudget budget)
    {
        budget.Check();
        if (string.IsNullOrWhiteSpace(nodeId) || nodeId.Length > 128) throw new OperationFailure(FailureCode.InvalidArgument, "A qualified node identity is required.");
        NodeGate node;
        lock (_gate)
        {
            if (!_nodes.TryGetValue(nodeId, out node!)) _nodes.Add(nodeId, node = new(_options.ActivePerNode));
            if (node.Occupants >= _options.ActivePerNode + _options.QueuedPerNode) throw Full("A search node is running too many reads; retry shortly.");
            node.Occupants++;
        }
        var acquired = false;
        try
        {
            await node.Active.WaitAsync(budget.Token);
            acquired = true;
            budget.Check();
            return new NodeLease(() => LeaveNode(nodeId, node, true));
        }
        catch (OperationCanceledException)
        {
            LeaveNode(nodeId, node, acquired);
            budget.Check();
            throw;
        }
        catch
        {
            LeaveNode(nodeId, node, acquired);
            throw;
        }
    }
    private void LeaveNode(string id, NodeGate node, bool acquired)
    {
        lock (_gate)
        {
            if (acquired) node.Active.Release();
            if (--node.Occupants == 0)
            {
                _nodes.Remove(id);
                node.Active.Dispose();
            }
        }
    }
    private static OperationFailure Full(string message) => new(FailureCode.ResourceExhausted, message);
    internal sealed class Counts { public int Active; public int Queued; }
    internal sealed class Waiting
    {
        public Guid TenantId { get; init; }
        public Guid ActorId { get; init; }
        public required Counts Tenant { get; init; }
        public required Counts Actor { get; init; }
        public required ReadBudget Budget { get; init; }
        public LinkedListNode<Waiting>? Position { get; set; }
        public TaskCompletionSource<RequestLease> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private sealed class NodeGate(int active)
    {
        public SemaphoreSlim Active { get; } = new(active);
        public int Occupants;
    }
    public sealed class RequestLease : IDisposable
    {
        private ReadAdmission? _owner;
        private readonly Waiting _request;
        internal RequestLease(ReadAdmission owner, Waiting request)
        {
            _owner = owner;
            _request = request;
        }
        public Task<IDisposable> EnterNodeAsync(string nodeId) =>
            (_owner ?? throw new ObjectDisposedException(nameof(RequestLease))).EnterNodeAsync(nodeId, _request.Budget);
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(_request);
    }
    private sealed class NodeLease(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
