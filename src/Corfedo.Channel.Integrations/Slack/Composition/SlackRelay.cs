using Corfedo.Channel.Integrations.Deliveries.Composition;
using Corfedo.Channel.Integrations.Slack.Relay;
using Corfedo.Runtime.Configuration;
using Corfedo.Troupe;

namespace Corfedo.Channel.Integrations.Slack.Composition;

/// <summary>
/// The relay's delivery of answers to Slack (<c>Integrations:Slack:Relay</c>, <see cref="SlackRelayDelivery"/>) on the shared delivery lease
/// source of <see cref="IntegrationRelay"/>.
/// </summary>
public sealed class SlackRelay : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<IntegrationRelay>().Requires<SlackIntegration>();
        component.Settings<SlackRelayOptions>();
    }
}
