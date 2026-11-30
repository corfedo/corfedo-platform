using Corfedo.Contracts.Execution;

namespace Corfedo.Runtime.Execution;

/// <summary>
/// The <see cref="IGateway"/> of one workload: each operation goes to the gateway of the destination role that owns it, in process with the
/// workload's local caller or remote over the workload's certificate. An operation of no destination the workload reaches is refused.
/// </summary>
public sealed class WorkloadGateway(OperationCatalogue catalogue, IReadOnlyDictionary<PlatformRole, IGateway> destinations) : IGateway
{
    public ValueTask<T> InvokeAsync<T>(IOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default) =>
        Destination(operation.GetType()).InvokeAsync(operation, authority, cancellationToken);

    public IAsyncEnumerable<T> StreamAsync<T>(IStreamOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default) =>
        Destination(operation.GetType()).StreamAsync(operation, authority, cancellationToken);

    private IGateway Destination(Type operation) =>
        catalogue.Find(operation) is { } descriptor && destinations.TryGetValue(descriptor.Owner, out var gateway)
            ? gateway : throw new OperationFailure(FailureCode.PermissionDenied, "This operation is not externally invocable.");
}
