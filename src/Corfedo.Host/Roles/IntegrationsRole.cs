using Corfedo.Channel.Integrations.Runs.Composition;
using Corfedo.Channel.Integrations.Slack.Composition;
using Corfedo.Channel.Integrations.Teams.Composition;
using Corfedo.Host.Process;
using Corfedo.Host.Transport;
using Corfedo.Troupe;

namespace Corfedo.Host.Roles;

/// <summary>The integrations role: inbound processing, each provider's part, the Socket Mode connections, the relay, the operations it owns and their destinations.</summary>
public sealed class IntegrationsRole : IRole
{
    public static string Name => "integrations";
    public void Compose(IRoleBuilder role) => role.Requires<PlatformProcess>().Requires<IntegrationsInbound>().Requires<SlackIntegration>()
        .Requires<SlackSocketMode>().Requires<SlackRelay>().Requires<TeamsIntegration>().Requires<TeamsRelay>().Requires<IntegrationsCalls>().Requires<IntegrationsHost>();
}
