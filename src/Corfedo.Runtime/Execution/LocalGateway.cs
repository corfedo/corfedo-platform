using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Security;

namespace Corfedo.Runtime.Execution;

/// <summary>Invokes operations in process as the process's local caller.</summary>
public sealed class LocalGateway(OperationInvoker invoker, InvocationCaller caller) : IGateway
{
    public ValueTask<T> InvokeAsync<T>(IOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default) =>
        invoker.InvokeAsync(operation, new(caller, authority), cancellationToken);

    public IAsyncEnumerable<T> StreamAsync<T>(IStreamOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default) =>
        invoker.StreamAsync(operation, new(caller, authority), cancellationToken);
}
