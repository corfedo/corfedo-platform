using Corfedo.Contracts.Execution;
using Corfedo.Data.Execution;

namespace Corfedo.Runtime.Execution;

public sealed class InvocationContext : ICurrentActor
{
    public Guid ActorId => Authority.ActorId;
    public Guid TenantId => Authority.TenantId;
    private InvocationAuthority? _authority;
    private DatabaseAccessScope? _systemScope;
    public InvocationAuthority Authority => _authority ?? throw new InvalidOperationException("Unbound invocation.");
    internal InvocationAuthority StepAuthority => _authority is { } authority
        ? authority : throw new OperationFailure(FailureCode.Unauthenticated, "Internal steps require an admitted actor scope.");

    /// <summary>The tenant a system invocation is bound to.</summary>
    public Guid SystemTenantId => _systemScope is { Kind: DatabaseAccessKind.System, TenantId: { } tenant }
        ? tenant : throw new InvalidOperationException("The invocation is not a tenant-bound system invocation.");

    internal void Bind(InvocationAuthority authority)
    {
        if (_authority is not null || _systemScope is not null)
            throw new InvalidOperationException("An invocation cannot be rebound.");
        _authority = authority with { };
    }

    // A setup operation keeps the actor's authority and works in a system scope bound to the actor's tenant.
    internal void BindSetup(InvocationAuthority authority)
    {
        if (_authority is not null || _systemScope is not null)
            throw new InvalidOperationException("An invocation cannot be rebound.");
        _authority = authority with { };
        _systemScope = new() { Kind = DatabaseAccessKind.System, TenantId = authority.TenantId };
    }

    internal void BindSystem(Guid? tenantId)
    {
        if (_authority is not null || _systemScope is not null)
            throw new InvalidOperationException("An invocation cannot be rebound.");
        if (tenantId == Guid.Empty)
            throw new ArgumentException("A system tenant must be a stored valid identity.", nameof(tenantId));
        _systemScope = new() { Kind = DatabaseAccessKind.System, TenantId = tenantId };
    }

    // Trusted identity operations, such as OAuth protocol handling, run without a tenant; tenant-owned rows are read by explicit predicate.
    internal void BindIdentity()
    {
        if (_authority is not null || _systemScope is not null)
            throw new InvalidOperationException("An invocation cannot be rebound.");
        _systemScope = new() { Kind = DatabaseAccessKind.Identity };
    }

    internal DatabaseAccessScope PersistenceScope()
    {
        if (_systemScope is not null) return _systemScope with { };
        var authority = Authority;
        return new() { Kind = DatabaseAccessKind.Tenant, TenantId = authority.TenantId, ActorId = authority.ActorId };
    }
}
