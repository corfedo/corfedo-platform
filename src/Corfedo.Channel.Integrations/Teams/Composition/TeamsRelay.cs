using Corfedo.Channel.Integrations.Deliveries.Composition;
using Corfedo.Channel.Integrations.Teams.Relay;
using Corfedo.Runtime.Configuration;
using Corfedo.Troupe;

namespace Corfedo.Channel.Integrations.Teams.Composition;

/// <summary>
/// The relay's delivery of answers to Teams (<c>Integrations:Teams:Relay</c>, <see cref="TeamsRelayDelivery"/>) on the shared delivery lease
/// source of <see cref="IntegrationRelay"/>.
/// </summary>
public sealed class TeamsRelay : IComponent
{
    public void Compose(IComponentBuilder component)
    {
        component.Requires<IntegrationRelay>().Requires<TeamsIntegration>();
        component.Settings<TeamsRelayOptions>();
    }
}
