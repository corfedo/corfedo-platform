namespace Corfedo.Contracts.Authorization;

/// <summary>Where the declared entitlement check of an actor operation runs.</summary>
public enum EntitlementCheck
{
    /// <summary>The invoker checks in the operation scope before the handler runs.</summary>
    Before,
    /// <summary>The handler acquires its lock inside its transaction, then calls <c>OperationAccess.RequireDeclaredAsync</c>.</summary>
    Locked,
    /// <summary>The operation orchestrates internal steps that check entitlement; only the delegated ceiling is checked centrally.</summary>
    Steps
}

/// <summary>Requires the declared permissions on the invocation's tenant.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class RequiresTenantAttribute(TenantPermissions permissions) : Attribute
{
    public TenantPermissions Permissions { get; } = permissions;
    public EntitlementCheck Check { get; set; }
}

/// <summary>Requires the declared permissions on the one repository named by the request's <see cref="RepositoryTargetAttribute"/> property.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class RequiresRepositoryAttribute(RepositoryPermissions permissions) : Attribute
{
    public RepositoryPermissions Permissions { get; } = permissions;
    public EntitlementCheck Check { get; set; }
}

/// <summary>Requires the declared permissions on every repository the operation reads; the handler queries the permitted set.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class RequiresRepositoriesAttribute(RepositoryPermissions permissions) : Attribute
{
    public RepositoryPermissions Permissions { get; } = permissions;
}

/// <summary>Requires only the actor; the handler performs an operation-specific identity check.</summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class RequiresActorAttribute : Attribute;

/// <summary>Marks the <c>long</c> repository identifier checked by <see cref="RequiresRepositoryAttribute"/>.</summary>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class RepositoryTargetAttribute : Attribute;
