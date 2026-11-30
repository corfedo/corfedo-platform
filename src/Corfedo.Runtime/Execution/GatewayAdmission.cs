using System.Threading.RateLimiting;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Persistence;

namespace Corfedo.Runtime.Execution;

/// <summary>
/// Bounds the concurrent Gateway-owned actor operations of this process. Calls beyond the active limit wait oldest first, so load past
/// saturation queues instead of contending for database connections; a full queue fails immediately with
/// <see cref="FailureCode.ResourceExhausted"/>. Each replica bounds itself.
/// </summary>
public sealed class GatewayAdmission : IDisposable
{
    private readonly ConcurrencyLimiter _limiter;

    public GatewayAdmission(int active)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(active, 1);
        Active = active;
        Queue = 8 * active;
        _limiter = new(new() { PermitLimit = Active, QueueLimit = Queue, QueueProcessingOrder = QueueProcessingOrder.OldestFirst });
    }

    public int Active { get; }
    public int Queue { get; }

    /// <summary>Two operations per processor, capped at the process's product connections.</summary>
    public static GatewayAdmission For(DatabasePools pools) => new(Math.Min(2 * Environment.ProcessorCount, pools.ProductConnections));

    /// <summary>Waits for a permit; cancellation removes the waiter from the queue.</summary>
    internal async ValueTask<RateLimitLease> EnterAsync(CancellationToken cancellationToken)
    {
        var lease = await _limiter.AcquireAsync(1, cancellationToken);
        if (lease.IsAcquired) return lease;
        lease.Dispose();
        throw new OperationFailure(FailureCode.ResourceExhausted, "Gateway operation admission is full.");
    }

    public void Dispose() => _limiter.Dispose();
}
