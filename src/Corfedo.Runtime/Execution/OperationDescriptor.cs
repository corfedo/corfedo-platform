using Corfedo.Contracts.Authorization;
using Corfedo.Contracts.Execution;

namespace Corfedo.Runtime.Execution;

public enum OperationKind { Actor, Step, System }
public enum OperationResource { None, Tenant, Repository, Repositories, Actor }

/// <summary>Generated, immutable metadata of one operation and its typed invoke delegate.</summary>
public abstract class OperationDescriptor
{
    private protected OperationDescriptor(string id, PlatformRole owner, OperationKind kind, RoleSet exposure,
        DelegatedPermissions requiredPermissions, OperationResource resource, EntitlementCheck check, bool readAdmitted, bool setupSystemScope)
    {
        Id = id;
        Owner = owner;
        Kind = kind;
        Exposure = exposure;
        RequiredPermissions = requiredPermissions;
        Resource = resource;
        Check = check;
        ReadAdmitted = readAdmitted;
        SetupSystemScope = setupSystemScope;
        KindTag = kind switch { OperationKind.Actor => "actor", OperationKind.Step => "step", _ => "system" };
    }

    public string Id { get; }
    public PlatformRole Owner { get; }
    public OperationKind Kind { get; }
    /// <summary>The platform roles whose workloads may invoke the operation.</summary>
    public RoleSet Exposure { get; }
    public DelegatedPermissions RequiredPermissions { get; }
    public OperationResource Resource { get; }
    public EntitlementCheck Check { get; }
    /// <summary>The handler bounds itself through Gateway read admission and takes no Gateway operation permit.</summary>
    public bool ReadAdmitted { get; }
    /// <summary>The actor operation runs in a system scope bound to the actor's tenant; only setup and recovery operations declare it.</summary>
    public bool SetupSystemScope { get; }
    public abstract Type Request { get; }
    public abstract bool IsStream { get; }
    internal string KindTag { get; }
}

public abstract class OperationDescriptor<T> : OperationDescriptor
{
    private protected OperationDescriptor(string id, PlatformRole owner, OperationKind kind, RoleSet exposure,
        DelegatedPermissions requiredPermissions, OperationResource resource, EntitlementCheck check, bool readAdmitted, bool setupSystemScope)
        : base(id, owner, kind, exposure, requiredPermissions, resource, check, readAdmitted, setupSystemScope) { }

    public sealed override bool IsStream => false;
    public abstract ValueTask<T> Invoke(IServiceProvider services, IOperation<T> operation, CancellationToken ct);
    public abstract long RepositoryTarget(IOperation<T> operation);
    /// <summary>Checks the request's presence.</summary>
    public abstract void CheckRequest(IOperation<T> operation);
}

public sealed class OperationDescriptor<TOperation, T>(string id, PlatformRole owner, OperationKind kind, RoleSet exposure,
    DelegatedPermissions requiredPermissions, OperationResource resource, EntitlementCheck check, bool readAdmitted, bool setupSystemScope,
    Func<IServiceProvider, TOperation, CancellationToken, ValueTask<T>> invoke, Func<TOperation, long>? repositoryTarget,
    OperationWire<TOperation>? wire = null)
    : OperationDescriptor<T>(id, owner, kind, exposure, requiredPermissions, resource, check, readAdmitted, setupSystemScope) where TOperation : class, IOperation<T>
{
    public override Type Request => typeof(TOperation);
    public override ValueTask<T> Invoke(IServiceProvider services, IOperation<T> operation, CancellationToken ct) =>
        invoke(services, (TOperation)operation, ct);

    public override long RepositoryTarget(IOperation<T> operation) => repositoryTarget is null
        ? throw new InvalidOperationException($"Operation {Id} declares no repository target.") : repositoryTarget((TOperation)operation);

    public override void CheckRequest(IOperation<T> operation) => wire?.CheckRequest((TOperation)operation);
}

public abstract class StreamOperationDescriptor<T> : OperationDescriptor
{
    private protected StreamOperationDescriptor(string id, PlatformRole owner, OperationKind kind, RoleSet exposure,
        DelegatedPermissions requiredPermissions, OperationResource resource, EntitlementCheck check, bool readAdmitted, bool setupSystemScope)
        : base(id, owner, kind, exposure, requiredPermissions, resource, check, readAdmitted, setupSystemScope) { }

    public sealed override bool IsStream => true;
    public abstract IAsyncEnumerable<T> Invoke(IServiceProvider services, IStreamOperation<T> operation, CancellationToken ct);
    public abstract long RepositoryTarget(IStreamOperation<T> operation);
    /// <summary>Checks the request's presence.</summary>
    public abstract void CheckRequest(IStreamOperation<T> operation);
}

public sealed class StreamOperationDescriptor<TOperation, T>(string id, PlatformRole owner, OperationKind kind, RoleSet exposure,
    DelegatedPermissions requiredPermissions, OperationResource resource, EntitlementCheck check, bool readAdmitted, bool setupSystemScope,
    Func<IServiceProvider, TOperation, CancellationToken, IAsyncEnumerable<T>> invoke, Func<TOperation, long>? repositoryTarget,
    OperationWire<TOperation>? wire = null)
    : StreamOperationDescriptor<T>(id, owner, kind, exposure, requiredPermissions, resource, check, readAdmitted, setupSystemScope) where TOperation : class, IStreamOperation<T>
{
    public override Type Request => typeof(TOperation);
    public override IAsyncEnumerable<T> Invoke(IServiceProvider services, IStreamOperation<T> operation, CancellationToken ct) =>
        invoke(services, (TOperation)operation, ct);

    public override long RepositoryTarget(IStreamOperation<T> operation) => repositoryTarget is null
        ? throw new InvalidOperationException($"Operation {Id} declares no repository target.") : repositoryTarget((TOperation)operation);

    public override void CheckRequest(IStreamOperation<T> operation) => wire?.CheckRequest((TOperation)operation);
}

/// <summary>
/// The generated wire checks of an exposed operation, which the invoker applies to in-process and remote calls alike: the request's presence
/// check. The message size bound is the transport's, enforced on remote calls by gRPC; in-process messages are bounded by the operations' own limits.
/// </summary>
public sealed class OperationWire<TOperation>(Action<TOperation> presence)
{
    public void CheckRequest(TOperation operation) => presence(operation);
}
