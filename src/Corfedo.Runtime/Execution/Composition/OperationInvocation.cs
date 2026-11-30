using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Configuration;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Corfedo.Runtime.Execution.Composition;

/// <summary>
/// Invocation over the operation catalogue: the invoker, the scoped invocation context, operation access and steps, and the Gateway admission
/// bounded by the product database's connection pool (<see cref="DatabaseConnectionSettings"/>). The invocation lifetimes (<c>Invocation</c>)
/// are validated alone; owners whose operations have budgets add their own <see cref="Microsoft.Extensions.Options.IValidateOptions{TOptions}"/>.
/// Tenant and repository operations checked before their handler resolve <see cref="Contracts.Authorization.IApplicationAccess"/> at run time,
/// which <see cref="ProductDatabase"/> registers; every serving process composes both through its process component. The application
/// registers the catalogue and the hosted owners.
/// </summary>
public sealed class OperationInvocation : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<DatabaseConnectionSettings>();
        component.Settings<InvocationLifetimeOptions>();
        component.Services(services =>
        {
            services.TryAddSingleton(TimeProvider.System);
            services.AddScoped<InvocationContext>().AddScoped<OperationAccess>().AddScoped<OperationSteps>()
                .AddSingleton(provider => GatewayAdmission.For(provider.GetRequiredService<DatabasePools>()))
                .AddSingleton<OperationInvoker>();
        });
    }
}
