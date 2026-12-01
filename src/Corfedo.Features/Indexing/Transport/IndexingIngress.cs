using Grpc.Core;

namespace Corfedo.Features.Indexing.Transport;

/// <summary>
/// Finite indexing gates of this Control, acquired before opening a product operation scope. Each replica bounds itself; a gate with no
/// waiting room turns away calls beyond its active limit.
/// </summary>
public sealed class IndexingIngress : IDisposable
{
    internal Gate Completion { get; } = new(8, 32);
    internal Gate Renewal { get; } = new(8, 32);
    internal Gate Claim { get; } = new(2, 0);
    internal Gate Progress { get; } = new(2, 0);
    internal Gate Purges { get; } = new(2, 0);

    internal sealed class Gate(int active, int waiting) : IDisposable
    {
        private readonly SemaphoreSlim _active = new(active);
        private int _occupants;
        public async Task<IDisposable?> EnterAsync(CancellationToken ct)
        {
            if (Interlocked.Increment(ref _occupants) > active + waiting)
            { Interlocked.Decrement(ref _occupants); return null; }
            try { await _active.WaitAsync(ct); return new Admission(this); }
            catch { Interlocked.Decrement(ref _occupants); throw; }
        }
        public void Dispose() => _active.Dispose();
        private sealed class Admission(Gate owner) : IDisposable
        {
            private int _disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                owner._active.Release(); Interlocked.Decrement(ref owner._occupants);
            }
        }
    }

    internal static RpcException Full() => new(new Status(StatusCode.ResourceExhausted, "Indexing RPC admission is full; retry within current authority."));

    public void Dispose()
    {
        Completion.Dispose(); Renewal.Dispose(); Claim.Dispose(); Progress.Dispose(); Purges.Dispose();
    }
}
