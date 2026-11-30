namespace Corfedo.Contracts.Execution;

/// <summary>
/// Invokes operations as one sending workload, keyed by its <see cref="PlatformRole"/> (Web, Api, Mcp or AiExecutor): each operation goes
/// to the destination role that owns it. The process composition fixes whether calls run in process or on a remote destination; admission,
/// authorization and execution are the same on both.
/// </summary>
public interface IGateway
{
    ValueTask<T> InvokeAsync<T>(IOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default);
    IAsyncEnumerable<T> StreamAsync<T>(IStreamOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default);
}
