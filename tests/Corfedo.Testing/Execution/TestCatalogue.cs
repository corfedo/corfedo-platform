using Corfedo.Contracts.Execution;
using Corfedo.Runtime.Execution;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Testing.Execution;

/// <summary>Registers a test assembly's generated catalogue and the handlers of the owners a test host hosts.</summary>
public static class TestCatalogue
{
    public static void Register(IServiceCollection services, HostedOwners owners, Action<IServiceCollection> catalogue,
        Action<IServiceCollection, PlatformRole> handlers)
    {
        catalogue(services);
        foreach (var owner in owners.Owners) handlers(services, owner);
    }
}
