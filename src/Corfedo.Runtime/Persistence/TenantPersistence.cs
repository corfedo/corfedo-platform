using Corfedo.Contracts.Execution;
using Corfedo.Data.Context;
using Corfedo.Data.DesignTime;
using Corfedo.Runtime.Audit;
using Corfedo.Runtime.Authorization;
using Corfedo.Runtime.Changes;
using Corfedo.Runtime.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Corfedo.Runtime.Persistence;

public static class TenantPersistence
{
    internal static IServiceCollection AddTenantPersistence(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        // Saves that add change feed rows wake the listeners of every process (ChangeFeedSignals).
        services.AddSingleton<ChangeFeedSignals>();
        services.AddSingleton(provider => provider.GetRequiredService<ChangeFeedSignals>()
            .Apply(ProductDatabaseOptions.Create(provider.GetRequiredService<DatabasePools>().Product)));
        services.AddScoped(provider => provider.GetRequiredService<InvocationContext>().PersistenceScope());
        services.AddScoped<CorfedoDbContext>().AddScoped<Corfedo.Contracts.Authorization.IApplicationAccess, CurrentAuthorization>();
        services.AddScoped<ICurrentActor>(provider => provider.GetRequiredService<InvocationContext>());
        // An operation's audit source is its invocation; system operations and other writers construct theirs explicitly.
        services.TryAddSingleton<AuditLog>();
        services.AddScoped(provider => AuditSource.Invocation(provider.GetRequiredService<InvocationContext>().Authority));
        return services;
    }
}
