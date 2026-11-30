using Corfedo.Channel.Integrations.Providers;
using Corfedo.Channel.Integrations.Runs.Composition;
using Corfedo.Channel.Integrations.Slack.Inbound;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;
using SlackWebApi = Corfedo.Features.Integrations.Slack.Composition.SlackWebApi;

namespace Corfedo.Channel.Integrations.Slack.Composition;

/// <summary>
/// Slack's processing of recorded requests, its link prompts and lifecycle events within <see cref="IntegrationsInbound"/>, selected by
/// provider through <see cref="SlackIntegrationProvider"/>.
/// </summary>
public sealed class SlackIntegration : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<IntegrationsInbound>().Requires<SlackWebApi>();
        component.Services(services => services.AddScoped<SlackInbound>().AddScoped<SlackLinkPrompts>().AddScoped<SlackLifecycle>()
            .AddSingleton<IIntegrationProvider, SlackIntegrationProvider>());
    }
}
