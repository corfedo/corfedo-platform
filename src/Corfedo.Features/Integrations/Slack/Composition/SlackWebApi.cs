using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Features.Integrations.Slack.Composition;

/// <summary>The Slack Web API client over the deployment's apps.</summary>
public sealed class SlackWebApi : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<SlackApps>();
        component.Services(services => services.AddHttpClient<Client.SlackWebApi>(client => client.Timeout = Client.SlackHttp.Timeout)
            .ConfigurePrimaryHttpMessageHandler(Client.SlackHttp.Handler));
    }
}
