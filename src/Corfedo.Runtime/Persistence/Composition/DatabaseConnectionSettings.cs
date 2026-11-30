using Corfedo.Runtime.Configuration;
using Corfedo.Troupe;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Corfedo.Runtime.Persistence.Composition;

/// <summary>
/// The product database connections (<see cref="DatabaseConnections"/>): the required runtime credential (<c>ConnectionStrings:Corfedo</c>)
/// and the authentication credential (<c>ConnectionStrings:Authentication</c>), which the components that use it require, each with its
/// optional password file (<c>Database:PasswordFiles:Corfedo</c>, <c>Database:PasswordFiles:Authentication</c>). Each key is
/// declared on its own, so a configuration check rejects any other connection key. The process's connection pools over them are
/// <see cref="DatabasePools"/>, sized by the process's connection budget (<c>Database:MaxConnections</c>, <see cref="DatabaseBudgetOptions"/>).
/// Startup logs how the budget is split and fails when it leaves too few product connections.
/// </summary>
public sealed class DatabaseConnectionSettings : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.ReadsConfiguration("ConnectionStrings:Corfedo");
        component.ReadsConfiguration("ConnectionStrings:Authentication", required: false);
        component.ReadsConfiguration(DatabaseLogin.PasswordFiles + ":Corfedo", required: false);
        component.ReadsConfiguration(DatabaseLogin.PasswordFiles + ":Authentication", required: false);
        component.Settings<DatabaseBudgetOptions>();
        component.Services(services => services.AddSingleton(provider => DatabaseConnections.Read(provider.GetRequiredService<IConfiguration>()))
            .AddSingleton(provider => new DatabasePools(provider.GetRequiredService<DatabaseConnections>(),
                provider.GetRequiredService<DatabaseBudgetOptions>(), provider.GetServices<DatabaseShare>())));
        component.Check((services, _) =>
        {
            var pools = services.GetRequiredService<DatabasePools>();
            services.GetRequiredService<ILogger<DatabasePools>>().LogInformation("Database connections: {Split}.", pools);
            return Task.CompletedTask;
        });
    }
}
