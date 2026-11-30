using Grpc.Core;

namespace Corfedo.Client.Transport;

/// <summary>A caller role's route to a remote owner: the owner's current channel generation and the workload token for the role.</summary>
public interface IRemoteRoute
{
    /// <summary>Leases the current generation for one call; the lease is disposed when the call ends.</summary>
    RemoteLease Acquire();
}

/// <summary>
/// One call's use of a channel generation: its call invoker, the workload token to send, and <see cref="Retired"/>, cancelled when the
/// generation is retired. A retiring generation is disposed after its last lease ends.
/// </summary>
public sealed class RemoteLease(CallInvoker invoker, string token, CancellationToken retired, Action release) : IDisposable
{
    private Action? _release = release;

    public CallInvoker Invoker { get; } = invoker;
    public string Token { get; } = token;
    public CancellationToken Retired { get; } = retired;

    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}
