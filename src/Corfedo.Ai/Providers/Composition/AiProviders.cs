using Corfedo.Ai.Providers.Connectivity;
using Corfedo.Runtime.Configuration;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Ai.Providers.Composition;

/// <summary>
/// The deployment's provider egress policy (<c>Ai:ProviderEgress</c>), the HTTP handler of provider calls under it and the Entra ID and Google
/// token caches over that handler, shared by the AI API's provider tests and model lists and by the executor's model calls.
/// </summary>
public sealed class AiProviders : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Settings<ProviderEgress>();
        component.Services(services => services
            .AddSingleton(provider => new ProviderHttp(provider.GetRequiredService<ProviderEgress>()))
            .AddSingleton<EntraTokens>()
            .AddSingleton<GoogleTokens>());
    }
}
