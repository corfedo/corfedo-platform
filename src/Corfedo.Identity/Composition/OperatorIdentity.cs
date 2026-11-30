using Corfedo.Identity.ApiKeys;
using Corfedo.Identity.OAuth.Issuer;
using Corfedo.Runtime.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Identity.Composition;

/// <summary>
/// What the Identity operator operations use in the operator command process: the OAuth stores, the client registry, the installation's API key
/// limits and, for operations that name a workspace's API address, the hosting settings.
/// </summary>
public static class OperatorIdentity
{
    public static void Register(IServiceCollection services, ApiKeyLimits apiKeys, HostingOptions? hosting)
    {
        OAuthStores.Register(services);
        services.AddScoped<ClientRegistry>().AddSingleton(apiKeys);
        if (hosting is not null) services.AddSingleton(hosting);
    }
}
