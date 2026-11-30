using System.Collections.Frozen;
using Corfedo.Contracts.Execution;
using Grpc.Core;

namespace Corfedo.Client.Transport;

/// <summary>
/// The gRPC method of one exposed operation: service <c>corfedo.operations.Operations</c>, the operation identifier as method name and
/// MessagePack marshallers. Instances are generated per host compilation from the operation catalogue.
/// </summary>
public abstract class OperationMethod
{
    public const string Service = "corfedo.operations.Operations";

    private protected OperationMethod(string id) => Id = id;

    public string Id { get; }
    public abstract Type Request { get; }
    public abstract void Accept(IOperationMethodBinder binder);
}

/// <summary>Binds each operation method with its typed request and result, without reflection.</summary>
public interface IOperationMethodBinder
{
    void Bind<TRequest, TResponse>(OperationMethod<TRequest, TResponse> method) where TRequest : class, IOperation<TResponse> where TResponse : class;
    void Bind<TRequest, TItem>(OperationStreamMethod<TRequest, TItem> method) where TRequest : class, IStreamOperation<TItem> where TItem : class;
}

public abstract class OperationMethod<T> : OperationMethod
{
    private protected OperationMethod(string id) : base(id) { }
    public abstract AsyncUnaryCall<T> Call(CallInvoker invoker, IOperation<T> operation, InvocationAuthority authority, CallOptions options);
    /// <summary>Rejects null non-nullable reference members anywhere in a deserialized result.</summary>
    public abstract void CheckResult(T result);
}

public sealed class OperationMethod<TRequest, TResponse>(string id, Action<TResponse> resultPresence)
    : OperationMethod<TResponse>(id)
    where TRequest : class, IOperation<TResponse> where TResponse : class
{
    public Method<RemoteCall<TRequest>, TResponse> Method { get; } =
        new(MethodType.Unary, Service, id, WireMarshallers.Call<TRequest>(), WireMarshallers.Message<TResponse>());

    public override Type Request => typeof(TRequest);
    public override void CheckResult(TResponse result) => resultPresence(result);
    public override void Accept(IOperationMethodBinder binder) => binder.Bind(this);
    public override AsyncUnaryCall<TResponse> Call(CallInvoker invoker, IOperation<TResponse> operation, InvocationAuthority authority, CallOptions options) =>
        invoker.AsyncUnaryCall(Method, null, options, new RemoteCall<TRequest>(authority, (TRequest)operation));
}

public abstract class OperationStreamMethod<T> : OperationMethod
{
    private protected OperationStreamMethod(string id) : base(id) { }
    public abstract AsyncServerStreamingCall<T> Call(CallInvoker invoker, IStreamOperation<T> operation, InvocationAuthority authority, CallOptions options);
    /// <summary>Rejects null non-nullable reference members anywhere in a deserialized stream item.</summary>
    public abstract void CheckResult(T item);
}

public sealed class OperationStreamMethod<TRequest, TItem>(string id, Action<TItem> resultPresence)
    : OperationStreamMethod<TItem>(id)
    where TRequest : class, IStreamOperation<TItem> where TItem : class
{
    public Method<RemoteCall<TRequest>, TItem> Method { get; } =
        new(MethodType.ServerStreaming, Service, id, WireMarshallers.Call<TRequest>(), WireMarshallers.Message<TItem>());

    public override Type Request => typeof(TRequest);
    public override void CheckResult(TItem item) => resultPresence(item);
    public override void Accept(IOperationMethodBinder binder) => binder.Bind(this);
    public override AsyncServerStreamingCall<TItem> Call(CallInvoker invoker, IStreamOperation<TItem> operation, InvocationAuthority authority, CallOptions options) =>
        invoker.AsyncServerStreamingCall(Method, null, options, new RemoteCall<TRequest>(authority, (TRequest)operation));
}

/// <summary>
/// The operation methods of one compilation and the compatibility value every call carries in <c>corfedo-schema</c>: the wire schema hash, or
/// with <see cref="WithProfiles"/> a hash over it and the declared serving profiles. Every call also carries its workload token in
/// <c>corfedo-workload</c>.
/// </summary>
public sealed class OperationMethods
{
    public const string SchemaHeader = "corfedo-schema", WorkloadHeader = "corfedo-workload";
    private readonly FrozenDictionary<Type, OperationMethod> _byType;

    public OperationMethods(string schemaHash, IEnumerable<OperationMethod> methods)
    {
        SchemaHash = schemaHash;
        _byType = methods.ToFrozenDictionary(x => x.Request);
    }

    /// <summary>The <c>corfedo-schema</c> value: a receiver rejects a call whose value differs from its own.</summary>
    public string SchemaHash { get; }

    /// <summary>
    /// The methods with a <c>corfedo-schema</c> value that also covers <paramref name="profiles"/>, so caller and receiver agree on the roles of
    /// every profile: the lowercase hex SHA-256 of the schema hash and one line per profile, ordered by name, of its name and its roles ordered by
    /// name, each line ending in a newline and its parts separated by spaces.
    /// </summary>
    public OperationMethods WithProfiles(IEnumerable<(string Name, IEnumerable<string> Roles)> profiles)
    {
        var canonical = new System.Text.StringBuilder(SchemaHash).Append('\n');
        foreach (var (name, roles) in profiles.OrderBy(profile => profile.Name, StringComparer.Ordinal))
            canonical.Append(name).Append(' ').AppendJoin(' ', roles.Order(StringComparer.Ordinal)).Append('\n');
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical.ToString()));
        return new(Convert.ToHexStringLower(hash), _byType.Values);
    }

    public IEnumerable<OperationMethod> Methods => _byType.Values;
    public OperationMethod? Find(Type request) => _byType.GetValueOrDefault(request);
}
