using System.Runtime.CompilerServices;
using Corfedo.Contracts.Execution;
using Grpc.Core;

namespace Corfedo.Client.Transport;

/// <summary>
/// Invokes operations on a remote owner through their generated gRPC methods, each call on the route's current channel generation with its
/// workload token. A stream whose generation is retired ends with <see cref="RemoteStreamEnds.ChannelRenewed"/>, so it reopens on the new
/// generation. A failed call never executes locally.
/// </summary>
public sealed class RemoteGateway(IRemoteRoute route, OperationMethods methods) : IGateway
{
    public async ValueTask<T> InvokeAsync<T>(IOperation<T> operation, InvocationAuthority authority, CancellationToken cancellationToken = default)
    {
        if (methods.Find(operation.GetType()) is not OperationMethod<T> method) throw NotInvocable();
        using var lease = route.Acquire();
        try
        {
            using var call = method.Call(lease.Invoker, operation, authority, new(Headers(lease), cancellationToken: cancellationToken));
            var result = await call.ResponseAsync;
            Check(() => method.CheckResult(result));
            return result;
        }
        catch (RpcException error) when (error.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested)
        { throw new OperationCanceledException(cancellationToken); }
        catch (RpcException error)
        {
            throw OperationFailures.ToApplication(error);
        }
    }

    public async IAsyncEnumerable<T> StreamAsync<T>(IStreamOperation<T> operation, InvocationAuthority authority,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (methods.Find(operation.GetType()) is not OperationStreamMethod<T> method) throw NotInvocable();
        using var lease = route.Acquire();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lease.Retired);
        using var call = method.Call(lease.Invoker, operation, authority, new(Headers(lease), cancellationToken: stop.Token));
        while (true)
        {
            bool next;
            try
            {
                next = await call.ResponseStream.MoveNext(stop.Token);
            }
            catch (Exception error)
                when ((error is RpcException { StatusCode: StatusCode.Cancelled } or OperationCanceledException) && stop.IsCancellationRequested)
            {
                if (cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(cancellationToken);
                throw new OperationFailure(FailureCode.Unavailable, RemoteStreamEnds.ChannelRenewed);
            }
            catch (RpcException error)
            {
                throw OperationFailures.ToApplication(error);
            }

            if (!next) break;
            var item = call.ResponseStream.Current;
            Check(() => method.CheckResult(item));
            yield return item;
        }
    }

    private Metadata Headers(RemoteLease lease) => new() { { OperationMethods.SchemaHeader, methods.SchemaHash }, { OperationMethods.WorkloadHeader, lease.Token } };

    // A result that lacks a required value comes from a destination whose contract differs from the caller's.
    private static void Check(Action check)
    {
        try
        {
            check();
        }
        catch (OperationFailure)
        {
            throw new OperationFailure(FailureCode.Internal, "The destination returned an incomplete result.");
        }
    }

    private static OperationFailure NotInvocable() => new(FailureCode.PermissionDenied, "This operation is not externally invocable.");
}
