using Corfedo.Contracts.Execution;
using Corfedo.Data.Execution;
using Corfedo.Runtime.Execution;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Testing.Execution;

/// <summary>
/// Explicit invocation scopes for read-helper unit tests and database slices, bound as the invoker binds an operation's scope; transport
/// tests use destination admission.
/// </summary>
public sealed class ActorOperation : IDisposable
{
    private readonly IServiceScope _scope;
    public IServiceProvider Services => _scope.ServiceProvider;
    public ActorOperation(IServiceProvider services, InvocationAuthority authority)
    {
        _scope = services.CreateScope();
        Bind(Services, authority);
    }
    /// <summary>Binds the invocation of the service scope <paramref name="scoped"/> to an actor's <paramref name="authority"/>.</summary>
    public static void Bind(IServiceProvider scoped, InvocationAuthority authority) => scoped.GetRequiredService<InvocationContext>().Bind(authority);
    /// <summary>
    /// Binds the invocation of the service scope <paramref name="scoped"/> as a system operation, bound to <paramref name="tenantId"/> when
    /// given, or as a trusted identity operation.
    /// </summary>
    public static void BindNonActor(IServiceProvider scoped, DatabaseAccessKind kind, Guid? tenantId = null) =>
        BindNonActor(scoped.GetRequiredService<InvocationContext>(), kind, tenantId);
    public static InvocationContext Context(InvocationAuthority authority)
    {
        var context = new InvocationContext(); context.Bind(authority); return context;
    }
    public static InvocationContext NonActorContext(DatabaseAccessKind kind)
    {
        var context = new InvocationContext();
        BindNonActor(context, kind, null);
        return context;
    }
    // A tenant-bound system invocation, as Worker subscribers and jobs run.
    public static InvocationContext SystemContext(Guid tenantId)
    {
        var context = new InvocationContext(); context.BindSystem(tenantId); return context;
    }
    public void Dispose() => _scope.Dispose();

    private static void BindNonActor(InvocationContext context, DatabaseAccessKind kind, Guid? tenantId)
    {
        if (kind == DatabaseAccessKind.System) context.BindSystem(tenantId);
        else if (kind == DatabaseAccessKind.Identity && tenantId is null) context.BindIdentity();
        else throw new ArgumentOutOfRangeException(nameof(kind));
    }
}
