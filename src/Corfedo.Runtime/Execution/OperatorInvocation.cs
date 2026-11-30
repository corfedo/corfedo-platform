using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Persistence;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Work;
using Corfedo.Work.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Corfedo.Runtime.Execution;

/// <summary>
/// The entry point of the operator commands: a one-shot process on the deployment credential that hosts only the
/// <see cref="PlatformRole.Operator"/> owner. Before anything else it refuses a database of another release and a login without the deployment
/// privilege. It then invokes the commands' system operations through the invoker, which binds their scope; the process's product pool uses
/// the deployment credential. Logs go to standard error; output that frameworks write to standard output directly is redirected by the caller.
/// </summary>
public sealed class OperatorInvocation : IAsyncDisposable
{
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(30);
    private readonly IHost _host;

    private OperatorInvocation(IHost host) => _host = host;

    /// <summary>Starts the process's services for <paramref name="command"/>, which names it in the refusal.</summary>
    /// <param name="services">Registers the Operator owner's handlers and the services they need.</param>
    public static async Task<OperatorInvocation> StartAsync(DatabaseLogin connection, string command, OperationCatalogue catalogue,
        Action<IServiceCollection> services, CancellationToken cancellationToken)
    {
        await SchemaMigration.AssertCompatibleAsync(connection, cancellationToken);
        await SchemaMigration.RequireDeploymentCredentialAsync(connection, command, cancellationToken);
        // The process registers every Operator handler but only the services of the command's operations, so building the provider does not
        // construct handlers the command never invokes, in any environment. Scoped services are still refused from the root provider.
        var builder = Host.CreateDefaultBuilder([])
            .UseDefaultServiceProvider(options =>
            {
                options.ValidateOnBuild = false;
                options.ValidateScopes = true;
            })
            .ConfigureLogging(logging => logging.ClearProviders().AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace))
            .ConfigureServices(collection =>
            {
                collection.TryAddSingleton(TimeProvider.System);
                collection.AddSingleton(new DatabaseConnections { Corfedo = connection }).AddSingleton(new DatabaseBudgetOptions())
                    .AddSingleton<DatabasePools>();
                collection.AddTenantPersistence();
                collection.AddScoped<InvocationContext>().AddScoped<OperationAccess>().AddScoped<OperationSteps>()
                    .AddSingleton(provider => GatewayAdmission.For(provider.GetRequiredService<DatabasePools>()))
                    .AddSingleton(new InvocationLifetimeOptions()).AddSingleton(catalogue).AddSingleton(new HostedOwners([PlatformRole.Operator]))
                    .AddSingleton<OperationInvoker>();
                services(collection);
                // The product database's change feed signals go through Corfedo Work's store when a command registers it, alone otherwise.
                if (!collection.Any(d => d.ServiceType == typeof(IWorkStore)))
                    collection.AddPostgreSqlSignals(provider => provider.GetRequiredService<DatabasePools>().Product, DurableWork.Schema);
            });
        var host = builder.Build();
        try
        {
            await host.StartAsync(cancellationToken);
        }
        catch
        {
            host.Dispose();
            throw;
        }

        return new(host);
    }

    /// <summary>Invokes <paramref name="operation"/>, bound to its tenant when it is a tenant operation.</summary>
    public ValueTask<T> InvokeAsync<T>(ISystemOperation<T> operation, CancellationToken cancellationToken) =>
        _host.Services.GetRequiredService<OperationInvoker>().InvokeSystemAsync(operation, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        using (var timeout = new CancellationTokenSource(StopTimeout)) await _host.StopAsync(timeout.Token);
        if (_host is IAsyncDisposable disposable) await disposable.DisposeAsync();
        else _host.Dispose();
    }
}
