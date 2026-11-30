using Corfedo.Client.Transport;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Security;
using Grpc.AspNetCore.Server;
using Grpc.AspNetCore.Server.Model;
using Grpc.Core;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Corfedo.Host.Transport;

/// <summary>
/// Serves every exposed operation of the hosted owners as its own gRPC method. Per call: the workload caller and the <c>corfedo-schema</c> header
/// are checked before the request is read, then the bound method deserializes it and runs it through <see cref="OperationInvoker"/>, which checks
/// its presence and maps unexpected exceptions as for an in-process call. A running stream ends with <see cref="FailureCode.Unauthenticated"/>
/// when a check every <c>Invocation:StreamRevalidationCadence</c> finds its caller's certificate no longer current, and with
/// <c>Workload:CallerAuthentication</c> <c>Token</c> with <see cref="FailureCode.Unavailable"/> at its workload token's expiry.
/// </summary>
public sealed class OperationEndpoint(OperationInvoker invoker, WorkloadTrust trust, InvocationLifetimeOptions lifetime, TimeProvider time)
{
    private static readonly object CallerKey = new(), ConnectionKey = new();

    public static void Register(IServiceCollection services)
    {
        services.AddGrpc().AddServiceOptions<OperationEndpoint>(options =>
        {
            options.MaxReceiveMessageSize = OperationMessages.MaximumBytes;
            options.MaxSendMessageSize = OperationMessages.MaximumBytes;
        });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IServiceMethodProvider<OperationEndpoint>, MethodProvider>());
    }


    private async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(OperationMethod<TRequest, TResponse> method, RemoteCall<TRequest> call,
        ServerCallContext context) where TRequest : class, IOperation<TResponse> where TResponse : class
    {
        try
        {
            return await invoker.InvokeAsync(call.Payload, new(Admission(context).Caller, call.Authority), context.CancellationToken);
        }
        catch (OperationFailure failure)
        {
            throw OperationFailures.ToTransport(failure);
        }
    }

    private async Task StreamAsync<TRequest, TItem>(OperationStreamMethod<TRequest, TItem> method, RemoteCall<TRequest> call,
        IServerStreamWriter<TItem> writer, ServerCallContext context) where TRequest : class, IStreamOperation<TItem> where TItem : class
    {
        var admission = Admission(context);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        OperationFailure? ended = null;
        void End(OperationFailure failure)
        {
            Interlocked.CompareExchange(ref ended, failure, null);
            try
            {
                stop.Cancel();
            }
            catch (ObjectDisposedException) { }
        }

        using var recheck = time.CreateTimer(_ =>
        {
            if (!trust.Current(admission))
                End(new(FailureCode.Unauthenticated, "The workload certificate is no longer current."));
        }, null, lifetime.StreamRevalidationCadence, lifetime.StreamRevalidationCadence);
        using var expiry = trust.Authentication == WorkloadCallerAuthentication.Token
            ? time.CreateTimer(_ => End(new(FailureCode.Unavailable, RemoteStreamEnds.TokenExpired)), null,
                Max(admission.TokenExpires - time.GetUtcNow(), TimeSpan.Zero), Timeout.InfiniteTimeSpan)
            : null;
        try
        {
            await foreach (var item in invoker.StreamAsync(call.Payload, new(admission.Caller, call.Authority), stop.Token))
                await writer.WriteAsync(item, stop.Token);
        }
        catch (Exception error) when (ended is not null && error is OperationCanceledException or OperationFailure)
        {
            throw OperationFailures.ToTransport(ended);
        }
        catch (OperationFailure failure)
        {
            throw OperationFailures.ToTransport(failure);
        }
    }

    private static TimeSpan Max(TimeSpan left, TimeSpan right) => left > right ? left : right;

    private static WorkloadAdmission Admission(ServerCallContext context) => (WorkloadAdmission)context.GetHttpContext().Items[CallerKey]!;

    /// <summary>
    /// Operation routes answer only on the internal listener, and it answers only operation routes; others are rejected before the body is
    /// read. An operation call then needs a trusted caller and the same wire schema.
    /// </summary>
    public static Task AdmitAsync(HttpContext http, RequestDelegate next)
    {
        var operation = IsOperation(http);
        if (operation != InternalTls.IsInternal(http))
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        return operation ? AdmitCallerAsync(http, next) : next(http);
    }

    public static bool IsOperation(HttpContext http) => http.Request.Path.StartsWithSegments("/" + OperationMethod.Service);

    /// <summary>
    /// Admits an operation call: a workload token that admits the caller for the operation's owner (bound to the connection's client certificate
    /// with <c>Certificate</c>), then the same <c>corfedo-schema</c> value. The connection's client certificate and its hash are cached in the
    /// connection items, a plain dictionary shared by the connection's concurrent HTTP/2 streams.
    /// </summary>
    public static async Task AdmitCallerAsync(HttpContext http, RequestDelegate next)
    {
        if (http.GetEndpoint()?.Metadata.GetMetadata<GrpcMethodMetadata>()?.Method.Name is not { } id
            || http.RequestServices.GetRequiredService<OperationCatalogue>().Find(id) is not { } operation)
        {
            await RejectAsync(http, StatusCode.Unimplemented, "The operation is not served here.");
            return;
        }

        var trust = http.RequestServices.GetRequiredService<WorkloadTrust>();
        WorkloadAdmission admission;
        try
        {
            WorkloadConnection? connection = null;
            if (trust.Authentication == WorkloadCallerAuthentication.Certificate)
            {
                var items = http.Features.Get<IConnectionItemsFeature>()!.Items;
                lock (items)
                {
                    items.TryGetValue(ConnectionKey, out var cached);
                    connection = WorkloadTrust.Connection(http.Connection.ClientCertificate, cached as WorkloadConnection);
                    items[ConnectionKey] = connection;
                }
            }

            admission = await trust.AdmitAsync(http.Request.Headers[OperationMethods.WorkloadHeader].ToString() is { Length: > 0 } token ? token : null,
                connection, operation.Owner);
        }
        catch (OperationFailure failure)
        {
            await RejectAsync(http, OperationFailures.Status(failure.Code), failure.Message);
            return;
        }

        if (http.Request.Headers[OperationMethods.SchemaHeader] != http.RequestServices.GetRequiredService<OperationMethods>().SchemaHash)
        {
            await RejectAsync(http, StatusCode.FailedPrecondition, "The caller runs a different wire schema or profile declarations.");
            return;
        }

        http.Items[CallerKey] = admission;
        await next(http);
    }

    // A trailers-only gRPC response: the status travels in the response headers and the request body is never read.
    private static Task RejectAsync(HttpContext http, StatusCode status, string message)
    {
        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.ContentType = "application/grpc";
        http.Response.Headers["grpc-status"] = ((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture);
        http.Response.Headers["grpc-message"] = Uri.EscapeDataString(message);
        return Task.CompletedTask;
    }

    // Binds the methods of the owners the process hosts; another owner's operation is not a route of this listener.
    private sealed class MethodProvider(OperationMethods methods, OperationCatalogue catalogue, HostedOwners owners) : IServiceMethodProvider<OperationEndpoint>
    {
        public void OnServiceMethodDiscovery(ServiceMethodProviderContext<OperationEndpoint> context)
        {
            foreach (var method in methods.Methods.Where(method => catalogue.Find(method.Request) is { } descriptor && owners.Contains(descriptor.Owner)))
                method.Accept(new Binder(context));
        }
    }

    private sealed class Binder(ServiceMethodProviderContext<OperationEndpoint> context) : IOperationMethodBinder
    {
        public void Bind<TRequest, TResponse>(OperationMethod<TRequest, TResponse> method)
            where TRequest : class, IOperation<TResponse> where TResponse : class =>
            context.AddUnaryMethod(method.Method, [], (endpoint, call, server) => endpoint.InvokeAsync(method, call, server).AsTask());

        public void Bind<TRequest, TItem>(OperationStreamMethod<TRequest, TItem> method)
            where TRequest : class, IStreamOperation<TItem> where TItem : class =>
            context.AddServerStreamingMethod(method.Method, [], (endpoint, call, writer, server) => endpoint.StreamAsync(method, call, writer, server));
    }
}
