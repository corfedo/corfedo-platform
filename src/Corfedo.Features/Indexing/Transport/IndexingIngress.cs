using Grpc.Core;

namespace Corfedo.Features.Indexing.Transport;

/// <summary>Finite per-process indexing gates acquired before opening a product operation scope.</summary>
internal static class IndexingIngress
{
    internal static readonly Gate Completion = new(8, 32);
    internal static readonly Gate Renewal = new(8, 32);
    internal static readonly Gate Claim = new(2, 0);
    internal static readonly Gate Progress = new(2, 0);
    internal static readonly Gate Purges = new(2, 0);
    internal sealed class Gate(int active, int waiting)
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
}
