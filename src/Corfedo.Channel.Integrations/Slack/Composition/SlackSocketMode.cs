using Corfedo.Channel.Integrations.Slack.SocketMode;
using Corfedo.Features.Integrations.Slack.Client;
using Corfedo.Runtime.Configuration;
using Corfedo.Runtime.Execution.Composition;
using Corfedo.Runtime.Persistence.Composition;
using Corfedo.Runtime.Security.Composition;
using Corfedo.Troupe;
using Microsoft.Extensions.DependencyInjection;

namespace Corfedo.Channel.Integrations.Slack.Composition;

/// <summary>
/// The Socket Mode connections of tenant apps (<c>Integrations:Slack:SocketMode</c>): the supervisor that holds their leases and records the
/// requests they receive, due on the inbound lease source. The connector's <c>apps.connections.open</c> calls use the Web API client's HTTP settings.
/// </summary>
public sealed class SlackSocketMode : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<ProductDatabase>().Requires<ProductSecrets>().Requires<DurableWork>().Requires<OperationInvocation>();
        component.Settings<SlackSocketModeOptions>();
        component.Services(services =>
        {
            services.AddSingleton(new SlackWebSockets()).AddHostedService<SlackSocketSupervisor>();
            services.AddHttpClient<SlackSocketConnector>(client => client.Timeout = SlackHttp.Timeout).ConfigurePrimaryHttpMessageHandler(SlackHttp.Handler);
        });
    }
}
