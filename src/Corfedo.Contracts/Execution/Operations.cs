namespace Corfedo.Contracts.Execution;

/// <summary>A unary operation. <see cref="Validate"/> runs in the invoker before the handler on every transport.</summary>
public interface IOperation<TResult> { void Validate() { } }
/// <summary>A server-streaming operation. <see cref="Validate"/> runs in the invoker before the handler on every transport.</summary>
public interface IStreamOperation<TItem> { void Validate() { } }
/// <summary>An internal step of an admitted operation; it runs with the parent authority and is never invocable by callers.</summary>
public interface IOperationStep<TResult> : IOperation<TResult>;
/// <summary>
/// A trusted operation without an actor; it is invoked only by in-process system callers. Operations implement it only through
/// <see cref="ITenantSystemOperation{TResult}"/> or <see cref="IInstallationOperation{TResult}"/>, which decide its database scope.
/// </summary>
public interface ISystemOperation<TResult> : IOperation<TResult>;
/// <summary>A system operation that changes or reads one workspace: the invoker binds its database scope to <see cref="TenantId"/>.</summary>
public interface ITenantSystemOperation<TResult> : ISystemOperation<TResult> { Guid TenantId { get; } }
/// <summary>A system operation of the installation, outside any one workspace: the invoker never binds it to a tenant.</summary>
public interface IInstallationOperation<TResult> : ISystemOperation<TResult>;
public readonly record struct Unit;

public interface IOperationHandler<in TOperation, TResult> where TOperation : IOperation<TResult>
{ ValueTask<TResult> Handle(TOperation operation, CancellationToken ct); }
public interface IStreamOperationHandler<in TOperation, TItem> where TOperation : IStreamOperation<TItem>
{ IAsyncEnumerable<TItem> Handle(TOperation operation, CancellationToken ct); }

/// <summary>Identifies an operation: a lower-case dotted identifier, area first, and its owning role.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class OperationAttribute(string id, PlatformRole owner) : Attribute
{
    public string Id { get; } = id;
    public PlatformRole Owner { get; } = owner;
}

/// <summary>
/// The stable name of an event type: a lower-case dotted identifier, area first. Subscription keys carry it instead of the CLR name, so a
/// renamed or moved type keeps its subscriptions.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class MessageAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}

/// <summary>
/// An event between areas: a <see cref="MessageAttribute"/> type its publisher hands to each subscription as a job in the transaction of the
/// change, partitioned by <see cref="TenantId"/>.
/// </summary>
public interface IEvent { Guid TenantId { get; } }

/// <summary>
/// The platform roles whose workloads may invoke an actor operation, locally or over their workload certificate. The channel an invocation
/// states is provenance and does not decide which operations it reaches.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class ExposeAttribute(params PlatformRole[] roles) : Attribute
{
    public IReadOnlyList<PlatformRole> Roles { get; } = roles;
}

/// <summary>
/// The handler enters Gateway read admission, which bounds it per instance, tenant, actor and engine node; the Gateway operation
/// limit of the invoker does not apply.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class ReadAdmittedAttribute : Attribute;

/// <summary>
/// The actor operation runs in a system scope bound to the invoking actor's tenant, which may write installation and identity rows, and keeps
/// the actor's authority. Only setup and recovery operations declare it; their handlers require the setup session's authority, so the scope
/// grants nothing on its own. An architecture test confines it to the setup area.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class SetupSystemScopeAttribute : Attribute;

/// <summary>A set of platform roles, one bit per <see cref="PlatformRole"/> value.</summary>
[Flags]
public enum RoleSet
{
    None = 0,
    Web = 1 << (int)PlatformRole.Web,
    Api = 1 << (int)PlatformRole.Api,
    Mcp = 1 << (int)PlatformRole.Mcp,
    Gateway = 1 << (int)PlatformRole.Gateway,
    Control = 1 << (int)PlatformRole.Control,
    Worker = 1 << (int)PlatformRole.Worker,
    AiApi = 1 << (int)PlatformRole.AiApi,
    AiExecutor = 1 << (int)PlatformRole.AiExecutor,
    Issuer = 1 << (int)PlatformRole.Issuer,
    Webhooks = 1 << (int)PlatformRole.Webhooks,
    Integrations = 1 << (int)PlatformRole.Integrations,
    AiScripts = 1 << (int)PlatformRole.AiScripts,
    Operator = 1 << (int)PlatformRole.Operator,
    Scim = 1 << (int)PlatformRole.Scim
}

public static class RoleSets
{
    public static RoleSet Of(PlatformRole role) => (RoleSet)(1 << (int)role);

    public static bool Contains(this RoleSet roles, PlatformRole role) => (roles & Of(role)) != RoleSet.None;
}

/// <summary>A set of invocation channels, one bit per <see cref="InvocationChannel"/>.</summary>
[Flags] public enum ChannelSet { None = 0, Browser = 1, Api = 2, Mcp = 4, Ai = 8, Issuer = 16, Integration = 32 }

public static class ChannelSets
{
    public static ChannelSet Of(InvocationChannel channel) => channel switch
    {
        InvocationChannel.Browser => ChannelSet.Browser, InvocationChannel.Api => ChannelSet.Api,
        InvocationChannel.Mcp => ChannelSet.Mcp, InvocationChannel.Ai => ChannelSet.Ai, InvocationChannel.Issuer => ChannelSet.Issuer,
        InvocationChannel.Integration => ChannelSet.Integration,
        _ => ChannelSet.None
    };

    /// <summary>The channel an authority asserts, or <see cref="ChannelSet.None"/> without provenance.</summary>
    public static ChannelSet Of(InvocationAuthority? authority) => Of(authority?.Provenance?.Channel ?? InvocationChannel.Unspecified);

    public static bool Contains(this ChannelSet channels, InvocationChannel channel) =>
        Of(channel) is var bit && bit != ChannelSet.None && (channels & bit) == bit;
}

/// <summary>
/// The bounds of operation calls. <see cref="MaximumBytes"/> is the internal listener's transport bound on a remote call's message: a request
/// with its authority, a unary result or a stream item. In-process messages are bounded by the operations' own limits.
/// </summary>
public static class OperationMessages
{
    // Twenty bounded history entries can exceed 4 MiB with large ID selections. This platform-role limit is separate from the engine's 4-MiB wire ceiling.
    public const int MaximumBytes = 8 * 1024 * 1024;

    public static OperationFailure TooLarge() => new(FailureCode.ResourceExhausted, "An operation message exceeds the size limit.");
    public static OperationFailure Missing() => new(FailureCode.InvalidArgument, "A required operation value is missing.");
}
