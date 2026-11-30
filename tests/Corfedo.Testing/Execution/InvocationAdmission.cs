using Corfedo.Contracts.Access;
using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Security;
using Corfedo.Testing.Composition;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Testing.Execution;

/// <summary>
/// Runs caller admission for a Gateway operation exposed to Web through <see cref="OperationInvocation"/> hosting no handlers. The database
/// is configured and never contacted.
/// </summary>
public static class InvocationAdmission
{
    public static async Task AdmitAsync(OperationCatalogue catalogue, TrustedInvocation invocation)
    {
        using var host = ComponentHost.Build<OperationInvocation>(new Dictionary<string, string?> { ["ConnectionStrings:Corfedo"] = "Host=localhost;Database=corfedo" },
            services => services.AddSingleton(new HostedOwners([PlatformRole.Gateway])).AddSingleton(catalogue));
        await host.Services.GetRequiredService<OperationInvoker>().InvokeAsync(new GetTenantAccessRequest(), invocation);
    }
}
