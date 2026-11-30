using Corfedo.Features.Integrations.Teams.Client;
using Corfedo.Runtime.Security.Composition;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Integrations.Teams.Composition;

/// <summary>App tokens from Entra with the apps' credentials: tenant apps' from their secret envelopes, deployment apps' from their files.</summary>
public sealed class TeamsEntra : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<TeamsApps>().Requires<ProductSecrets>();
        component.Services(services =>
        {
            services.AddSingleton(new TeamsCredentialShare()).AddScoped<TeamsCredentials>();
            services.AddHttpClient<Client.TeamsEntra>(client => client.Timeout = TeamsHttp.Timeout).ConfigurePrimaryHttpMessageHandler(TeamsHttp.Handler);
        });
    }
}
