using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Runtime.Execution;

/// <summary>
/// Starts a trusted identity operation in the current service scope, such as OAuth protocol handling for one HTTP request or a
/// maintenance run. The scope's database context then has the tenant-free identity access kind. Tenant operations never use this:
/// they are bound by <see cref="OperationInvoker"/> from trusted authority.
/// </summary>
public static class IdentityOperationScope
{
    public static void Begin(IServiceProvider scoped) => scoped.GetRequiredService<InvocationContext>().BindIdentity();
}
